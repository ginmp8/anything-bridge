"""Write and compare an offline physical file inventory for a package tree.

The sidecar lists every regular file below the publish directory after embedded
evidence is written, including dependency JSON, runtime files, native files, and
the embedded unsigned evidence JSON. No file in the package tree is excluded. The
sidecar itself, package-evidence.json, and SHA256SUMS live outside that tree.
Path, byte length, and SHA-256 comparison is consistency evidence, not authentication.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
from pathlib import Path
import stat

from linux_package_archive import MAX_MEMBERS, MAX_UNCOMPRESSED_BYTES

FILE_INVENTORY_NAME = "anything-bridge.package-file-inventory.json"
_MAX_INVENTORY_BYTES = 4 * 1024 * 1024


def _validate_relative_path(value: object) -> str:
    if not isinstance(value, str) or not value or "\\" in value or ":" in value:
        raise ValueError("Package file inventory contains an invalid relative path")
    components = value.split("/")
    if value.startswith("/") or any(component in {"", ".", ".."} for component in components):
        raise ValueError("Package file inventory contains an invalid relative path")
    return value


def _observe_files(package_directory: Path) -> list[dict[str, object]]:
    root = package_directory.resolve(strict=True)
    if not root.is_dir():
        raise ValueError("Package inventory source must be a directory")

    records: list[dict[str, object]] = []

    def visit(directory: Path) -> None:
        for path in directory.iterdir():
            if path.is_symlink():
                raise ValueError("Package file inventory does not accept symbolic links")
            if path.is_dir():
                visit(path)
            elif path.is_file():
                relative_path = path.relative_to(root).as_posix()
                _validate_relative_path(relative_path)
                with path.open("rb") as stream:
                    digest = hashlib.file_digest(stream, "sha256").hexdigest()
                records.append({"path": relative_path, "sizeBytes": path.stat().st_size, "sha256": digest})
            else:
                raise ValueError("Package file inventory encountered a non-regular file")

    visit(root)
    records.sort(key=lambda record: record["path"])
    return records


def write_file_inventory(package_directory: Path, sidecar_path: Path) -> list[dict[str, object]]:
    """Write an ordered sidecar from the final package staging tree."""
    records = _observe_files(package_directory)
    sidecar_path.write_text(
        json.dumps(records, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    return records


def _read_expected_inventory(sidecar_path: Path) -> list[dict[str, object]]:
    try:
        value = json.loads(sidecar_path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError("Cannot read package file inventory as UTF-8 JSON") from error
    if not isinstance(value, list):
        raise ValueError("Package file inventory must be a JSON array")

    records: list[dict[str, object]] = []
    paths: set[str] = set()
    for record in value:
        if not isinstance(record, dict) or set(record) != {"path", "sizeBytes", "sha256"}:
            raise ValueError("Package file inventory entries must contain only path, sizeBytes, and sha256")
        relative_path = _validate_relative_path(record["path"])
        size_bytes = record["sizeBytes"]
        if type(size_bytes) is not int or size_bytes < 0:
            raise ValueError("Package file inventory byte lengths must be non-negative integers")
        digest = record["sha256"]
        if not isinstance(digest, str) or re.fullmatch(r"[0-9a-f]{64}", digest) is None:
            raise ValueError("Package file inventory SHA-256 must be 64 lowercase hexadecimal characters")
        if relative_path in paths:
            raise ValueError("Package file inventory contains a duplicate path")
        paths.add(relative_path)
        records.append({"path": relative_path, "sizeBytes": size_bytes, "sha256": digest})

    if records != sorted(records, key=lambda record: record["path"]):
        raise ValueError("Package file inventory entries must be in ordinal path order")
    return records


def verify_file_inventory(sidecar_path: Path, extracted_directory: Path) -> None:
    """Compare a fixed sidecar with files independently observed after extraction."""
    expected = _read_expected_inventory(sidecar_path)
    observed = _observe_files(extracted_directory)
    if expected != observed:
        raise ValueError("Extracted package file inventory does not match the expected sidecar")


def _open_directory_chain(path: Path) -> int:
    if not path.is_absolute() or ".." in path.parts or path.resolve(strict=True) != path:
        raise ValueError("Stage path must be absolute, canonical, and contain no aliases")
    descriptor = os.open("/", os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        for component in path.parts[1:]:
            child = os.open(component, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=descriptor)
            os.close(descriptor)
            descriptor = child
        return descriptor
    except BaseException:
        os.close(descriptor)
        raise


def verify_private_stage_inventory(sidecar_path: Path, stage: Path, verified_package: Path) -> None:
    """Compare a private Linux stage through bounded, nofollow opened handles."""
    if sidecar_path.stat().st_size > _MAX_INVENTORY_BYTES:
        raise ValueError("Package file inventory exceeds its sidecar bound")
    expected = _read_expected_inventory(sidecar_path)
    if len(expected) > MAX_MEMBERS or sum(record["sizeBytes"] for record in expected) > MAX_UNCOMPRESSED_BYTES:
        raise ValueError("Package file inventory exceeds the Linux package bounds")
    expected_files = {record["path"]: record for record in expected}
    expected_dirs = {path.relative_to(verified_package).as_posix(): stat.S_IMODE(path.stat().st_mode)
                     for path in verified_package.rglob("*") if path.is_dir()}
    expected_modes = {name: stat.S_IMODE((verified_package / name).stat().st_mode) for name in expected_files}
    observed_dirs: set[str] = set()

    root = _open_directory_chain(stage)
    try:
        root_info = os.fstat(root)
        if (not stat.S_ISDIR(root_info.st_mode) or root_info.st_uid != os.geteuid()
                or stat.S_IMODE(root_info.st_mode) != 0o700):
            raise ValueError("Stage root must be an owner-owned mode 0700 directory")
        observed: list[dict[str, object]] = []
        directories: list[tuple[int, str, tuple[int, int]]] = [(root, "", (root_info.st_dev, root_info.st_ino))]
        owned: list[int] = []
        entry_count = 0
        total_bytes = 0
        try:
            index = 0
            while index < len(directories):
                parent, prefix, parent_identity = directories[index]
                index += 1
                before_dir = os.fstat(parent)
                if (before_dir.st_dev, before_dir.st_ino) != parent_identity or not stat.S_ISDIR(before_dir.st_mode):
                    raise ValueError("Stage directory identity changed during verification")
                with os.scandir(parent) as entries:
                    names = (entry.name for entry in entries)
                    for name in names:
                        entry_count += 1
                        if entry_count > MAX_MEMBERS:
                            raise ValueError("Stage exceeds the Linux package member bound")
                        if not name or name in {".", ".."} or "/" in name or "\\" in name or ":" in name:
                            raise ValueError("Stage contains an invalid path component")
                        relative = f"{prefix}/{name}" if prefix else name
                        info = os.stat(name, dir_fd=parent, follow_symlinks=False)
                        if stat.S_ISDIR(info.st_mode):
                            if relative not in expected_dirs or stat.S_IMODE(info.st_mode) != expected_dirs[relative]:
                                raise ValueError("Stage directory is absent from the verified archive or its mode changed")
                            child = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)
                            opened = os.fstat(child)
                            if ((opened.st_dev, opened.st_ino) != (info.st_dev, info.st_ino)
                                    or opened.st_uid != os.geteuid()
                                    or stat.S_IMODE(opened.st_mode) != expected_dirs[relative]):
                                os.close(child)
                                raise ValueError("Stage directory identity or ownership changed")
                            owned.append(child)
                            observed_dirs.add(relative)
                            directories.append((child, relative, (opened.st_dev, opened.st_ino)))
                        elif stat.S_ISREG(info.st_mode):
                            if relative not in expected_files or info.st_size != expected_files[relative]["sizeBytes"]:
                                raise ValueError("Stage file is absent from the verified archive or its length changed")
                            descriptor = os.open(name, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW, dir_fd=parent)
                            try:
                                opened = os.fstat(descriptor)
                                identity = (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns)
                                actual = (opened.st_dev, opened.st_ino, opened.st_size, opened.st_mtime_ns, opened.st_ctime_ns)
                                if (not stat.S_ISREG(opened.st_mode) or opened.st_uid != os.geteuid() or opened.st_nlink != 1
                                        or identity != actual or opened.st_size > MAX_UNCOMPRESSED_BYTES
                                        or stat.S_IMODE(opened.st_mode) != expected_modes[relative]):
                                    raise ValueError("Stage file is not a stable owner-owned regular file")
                                total_bytes += opened.st_size
                                if total_bytes > MAX_UNCOMPRESSED_BYTES:
                                    raise ValueError("Stage exceeds the Linux package byte bound")
                                digest = hashlib.sha256()
                                remaining = opened.st_size
                                while remaining:
                                    chunk = os.read(descriptor, min(1024 * 1024, remaining))
                                    if not chunk:
                                        raise ValueError("Stage file changed during verification")
                                    digest.update(chunk)
                                    remaining -= len(chunk)
                                after = os.fstat(descriptor)
                                if (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns, after.st_ctime_ns) != actual:
                                    raise ValueError("Stage file changed during verification")
                                observed.append({"path": relative, "sizeBytes": opened.st_size, "sha256": digest.hexdigest()})
                            finally:
                                os.close(descriptor)
                        else:
                            raise ValueError("Stage contains a symbolic link or special file")
                after_dir = os.fstat(parent)
                if (after_dir.st_dev, after_dir.st_ino, after_dir.st_mtime_ns, after_dir.st_ctime_ns) != (
                    before_dir.st_dev, before_dir.st_ino, before_dir.st_mtime_ns, before_dir.st_ctime_ns
                ):
                    raise ValueError("Stage directory changed during verification")
            observed.sort(key=lambda record: record["path"])
            # Re-open the named stage without following links to reject root replacement.
            named = _open_directory_chain(stage)
            try:
                named_info = os.fstat(named)
                if (named_info.st_dev, named_info.st_ino) != (root_info.st_dev, root_info.st_ino):
                    raise ValueError("Named stage root changed during verification")
            finally:
                os.close(named)
        finally:
            for descriptor in owned:
                os.close(descriptor)
    finally:
        os.close(root)
    if expected != observed or observed_dirs != set(expected_dirs):
        raise ValueError("Private staged package does not match the original artifact inventory")
