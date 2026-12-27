"""Bounded ZIP extraction with deterministic Windows path semantics."""

from __future__ import annotations

from pathlib import Path
import stat
import zipfile

from linux_package_archive import MAX_MEMBERS, MAX_UNCOMPRESSED_BYTES

_CHUNK_SIZE = 1024 * 1024
_DEVICE_NAMES = {"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
                 *(f"{prefix}{digit}" for prefix in ("COM", "LPT") for digit in "123456789¹²³")}


def _parts(info: zipfile.ZipInfo) -> tuple[list[str], bool]:
    name = info.orig_filename
    is_directory = name.endswith("/")
    if "\x00" in name:
        raise ValueError("Raw NUL in ZIP member filename")
    if not name or name != info.filename or "\\" in name or name.startswith("/"):
        raise ValueError(f"Unsafe Windows archive member path: {name!r}")
    raw_parts = name[:-1].split("/") if is_directory else name.split("/")
    if any(part in {"", ".", ".."} for part in raw_parts):
        raise ValueError(f"Unsafe Windows archive member path: {name!r}")
    for part in raw_parts:
        if any(ord(char) < 32 for char in part) or any(char in '<>:"|?*' for char in part):
            raise ValueError(f"Windows-special archive path component: {name!r}")
        if part.startswith(" ") or part.endswith((".", " ")):
            raise ValueError(f"Windows-aliased archive path component: {name!r}")
        stem = part.split(".", 1)[0].rstrip(" ").upper()
        if stem in _DEVICE_NAMES:
            raise ValueError(f"Windows reserved device name in archive path: {name!r}")
    return raw_parts, is_directory


def _validated_members(archive: zipfile.ZipFile) -> list[tuple[zipfile.ZipInfo, list[str], bool]]:
    result = []
    paths: dict[str, bool] = {}
    spellings: dict[str, str] = {}
    total = 0
    infos = archive.infolist()
    if len(infos) > MAX_MEMBERS:
        raise ValueError(f"Package exceeds {MAX_MEMBERS} archive members")
    for info in infos:
        parts, trailing_directory = _parts(info)
        mode = (info.external_attr >> 16) & 0xFFFF
        kind = stat.S_IFMT(mode)
        is_directory = trailing_directory or kind == stat.S_IFDIR
        if kind not in {0, stat.S_IFREG, stat.S_IFDIR} or (kind == stat.S_IFDIR) != is_directory:
            raise ValueError(f"Unsupported ZIP member type: {info.filename}")
        if info.flag_bits & 1:
            raise ValueError(f"Encrypted ZIP members are unsupported: {info.filename}")
        if info.external_attr & 0x400:
            raise ValueError(f"Windows reparse-point ZIP member is unsupported: {info.filename}")
        if info.file_size < 0 or info.compress_size < 0:
            raise ValueError(f"Invalid ZIP member size: {info.filename}")
        if is_directory and info.file_size != 0:
            raise ValueError(f"Directory ZIP member contains data: {info.filename}")
        total += info.file_size
        if total > MAX_UNCOMPRESSED_BYTES:
            raise ValueError(f"Package exceeds {MAX_UNCOMPRESSED_BYTES} uncompressed bytes")
        key = "/".join(parts).casefold()
        if key in paths:
            raise ValueError(f"Duplicate or case-colliding ZIP path: {info.filename}")
        for length in range(1, len(parts) + 1):
            spelling = "/".join(parts[:length])
            prior = spellings.setdefault(spelling.casefold(), spelling)
            if prior != spelling:
                raise ValueError(f"Case-colliding ZIP path component: {info.filename}")
        for index in range(1, len(parts)):
            parent = "/".join(parts[:index]).casefold()
            if parent in paths and not paths[parent]:
                raise ValueError(f"ZIP path descends through a regular file: {info.filename}")
        if not is_directory and any(path.startswith(key + "/") for path in paths):
            raise ValueError(f"ZIP file replaces an existing directory: {info.filename}")
        paths[key] = is_directory
        result.append((info, parts, is_directory))
    return result


def extract_bounded(archive_path: Path, destination: Path) -> None:
    """Validate the full ZIP manifest, then stream regular files without replacement."""
    root = destination.resolve(strict=True)
    if not root.is_dir() or any(root.iterdir()):
        raise ValueError("Extraction destination must be an empty directory")
    actual_total = 0
    try:
        with zipfile.ZipFile(archive_path) as archive:
            members = _validated_members(archive)
            for _, parts, _ in members:
                target = root.joinpath(*parts)
                if not target.resolve(strict=False).is_relative_to(root):
                    raise ValueError("ZIP member escapes extraction directory")
            for info, parts, is_directory in members:
                target = root.joinpath(*parts)
                if is_directory:
                    target.mkdir(mode=0o755, parents=True, exist_ok=True)
                    continue
                target.parent.mkdir(mode=0o755, parents=True, exist_ok=True)
                member_total = 0
                with archive.open(info, "r") as source, target.open("xb") as output:
                    while chunk := source.read(_CHUNK_SIZE):
                        member_total += len(chunk)
                        actual_total += len(chunk)
                        if member_total > info.file_size or actual_total > MAX_UNCOMPRESSED_BYTES:
                            raise ValueError("ZIP expanded data exceeds declared or configured bounds")
                        output.write(chunk)
                if member_total != info.file_size:
                    raise ValueError(f"ZIP member size does not match its declaration: {info.filename}")
    except (zipfile.BadZipFile, EOFError, OSError, RuntimeError, NotImplementedError) as error:
        raise ValueError(f"Invalid or corrupt Windows package ZIP: {error}") from error
