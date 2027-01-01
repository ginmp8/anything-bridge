"""Bounded, non-following extraction for the Linux package consumer."""

from __future__ import annotations

import gzip
from pathlib import Path
import shutil
import tarfile
import zlib

MAX_MEMBERS = 20_000
MAX_UNCOMPRESSED_BYTES = 1_073_741_824
_FILE_MODES = {0o644, 0o664, 0o744, 0o755, 0o764, 0o775}
_DIRECTORY_MODES = {0o755, 0o775}
_DIRECTORY_MODE = 0o755


def _parts(member: tarfile.TarInfo) -> list[str]:
    raw = member.name
    if raw.startswith("./"):
        raw = raw[2:]
    if member.isdir() and raw.endswith("/"):
        raw = raw[:-1]
    if not raw or "\\" in raw or raw.startswith("/") or "\x00" in raw:
        raise ValueError(f"Unsafe archive member path: {member.name!r}")
    parts = raw.split("/")
    if any(part in {"", ".", ".."} for part in parts):
        raise ValueError(f"Unsafe archive member path: {member.name!r}")
    return parts


def _check_gzip_expansion(archive_path: Path) -> None:
    expanded = 0
    try:
        with gzip.open(archive_path, "rb") as stream:
            while chunk := stream.read(1024 * 1024):
                expanded += len(chunk)
                if expanded > MAX_UNCOMPRESSED_BYTES:
                    raise ValueError(
                        f"Package exceeds {MAX_UNCOMPRESSED_BYTES} uncompressed archive bytes"
                    )
    except (gzip.BadGzipFile, EOFError, OSError, zlib.error) as error:
        raise ValueError(f"Invalid or corrupt Linux package gzip stream: {error}") from error


def _validated_members(archive: tarfile.TarFile) -> list[tarfile.TarInfo]:
    members: list[tarfile.TarInfo] = []
    paths: dict[str, bool] = {}
    total = 0
    root_seen = False
    component_spellings: dict[str, str] = {}
    count = 0
    for member in archive:
        count += 1
        if count > MAX_MEMBERS:
            raise ValueError(f"Package exceeds {MAX_MEMBERS} archive members")
        raw = member.name
        is_directory = member.isdir()
        is_regular = member.type in {tarfile.REGTYPE, tarfile.AREGTYPE} and member.sparse is None
        if not (is_regular or is_directory):
            raise ValueError(f"Unsupported archive member type: {raw}")
        mode = member.mode & 0o7777
        if (is_directory and mode not in _DIRECTORY_MODES) or (is_regular and mode not in _FILE_MODES):
            raise ValueError(f"Unexpected archive member permissions: {raw}")
        # shutil.make_archive(..., 'gztar', publish) writes one root '.' entry and './' names.
        # Accept that prefix only once; canonical names participate in all collision checks.
        if raw in {".", "./"}:
            if not is_directory or root_seen:
                raise ValueError("Invalid or repeated archive root")
            root_seen = True
            continue
        parts = _parts(member)
        normalized = "/".join(parts)
        collision_key = normalized.casefold()
        if collision_key in paths:
            raise ValueError(f"Duplicate or colliding archive path: {raw}")
        for length in range(1, len(parts) + 1):
            spelling = "/".join(parts[:length])
            previous = component_spellings.setdefault(spelling.casefold(), spelling)
            if previous != spelling:
                raise ValueError(f"Case-colliding archive path component: {raw}")
        if member.isfile():
            if member.size < 0:
                raise ValueError(f"Invalid archive member size: {raw}")
            total += member.size
            if total > MAX_UNCOMPRESSED_BYTES:
                raise ValueError(f"Package exceeds {MAX_UNCOMPRESSED_BYTES} uncompressed bytes")
        for index in range(1, len(parts)):
            parent = "/".join(parts[:index]).casefold()
            if parent in paths and not paths[parent]:
                raise ValueError(f"Archive path descends through a regular file: {raw}")
        if not is_directory and any(existing.startswith(collision_key + "/") for existing in paths):
            raise ValueError(f"Archive path replaces a directory: {raw}")
        paths[collision_key] = is_directory
        members.append(member)
    return members


def extract_bounded(archive_path: Path, destination: Path) -> None:
    """Validate every tar header before writing any member, then copy regular files only."""
    root = destination.resolve(strict=True)
    if not root.is_dir() or any(root.iterdir()):
        raise ValueError("Extraction destination must be an empty directory")
    _check_gzip_expansion(archive_path)
    try:
        with tarfile.open(archive_path, mode="r:gz") as archive:
            members = _validated_members(archive)
            for member in members:
                parts = _parts(member)
                target = root.joinpath(*parts)
                if not target.resolve(strict=False).is_relative_to(root):
                    raise ValueError(f"Archive member escapes extraction directory: {member.name}")
            for member in members:
                target = root.joinpath(*_parts(member))
                if member.isdir():
                    target.mkdir(mode=_DIRECTORY_MODE, parents=True, exist_ok=True)
                    target.chmod(_DIRECTORY_MODE)
                    continue
                target.parent.mkdir(mode=_DIRECTORY_MODE, parents=True, exist_ok=True)
                source = archive.extractfile(member)
                if source is None:
                    raise ValueError(f"Cannot read regular archive member: {member.name}")
                with source, target.open("xb") as output:
                    shutil.copyfileobj(source, output, length=1024 * 1024)
                target.chmod(0o755 if member.mode & 0o100 else 0o644)
    except (tarfile.TarError, EOFError, OSError) as error:
        raise ValueError(f"Invalid or corrupt Linux package archive: {error}") from error
