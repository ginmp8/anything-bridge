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
import re
from pathlib import Path

FILE_INVENTORY_NAME = "anything-bridge.package-file-inventory.json"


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
