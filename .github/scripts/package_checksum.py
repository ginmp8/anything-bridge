"""Strict SHA256SUMS validation for the single-file package artifacts."""

from pathlib import Path
import re

from package_evidence import sha256_file


def verify_checksum(artifact_directory: Path, archive: Path) -> None:
    try:
        lines = (artifact_directory / "SHA256SUMS").read_text(encoding="ascii").splitlines()
    except (OSError, UnicodeDecodeError) as error:
        raise ValueError("Cannot read SHA256SUMS as ASCII") from error
    if len(lines) != 1:
        raise ValueError("Expected exactly one checksum entry")
    match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9._-]+)", lines[0])
    if match is None or match.group(2) != archive.name:
        raise ValueError(f"Checksum entry must name {archive.name}")
    if sha256_file(archive) != match.group(1):
        raise ValueError("Linux package checksum verification failed")
