"""Verify and run the exact native macOS package downloaded from this workflow run."""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import platform
import re
import subprocess
import tempfile

from linux_package_archive import extract_bounded
from macos_package_arch import runtime_identifier
from package_checksum import verify_checksum
from package_runtime_config import verify_runtime_config
from package_cli_identity import verify_cli_version
from package_trx_acceptance import verify_packaged_trx
from package_trx_acceptance_fixtures import run_package_trx_acceptance_fixtures
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
)


def main() -> None:
    run_package_trx_acceptance_fixtures()
    from macos_package_fixtures import run_macos_package_fixtures

    run_macos_package_fixtures()
    parser = argparse.ArgumentParser()
    parser.add_argument("artifact_directory", type=Path)
    arguments = parser.parse_args()
    build_sha = os.environ.get("BUILD_SHA", "")
    if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
        raise SystemExit("BUILD_SHA must be the 40-character lowercase SHA for this workflow run")
    try:
        rid = runtime_identifier(os.environ.get("RUNNER_ARCH", ""), platform.machine(), platform.system())
    except ValueError as error:
        raise SystemExit(str(error)) from error
    artifact_directory = arguments.artifact_directory.resolve(strict=True)
    if not artifact_directory.is_dir():
        raise SystemExit("Artifact path must be a directory")
    archive = artifact_directory / f"anything-bridge-{rid}-{build_sha}.tar.gz"
    expected_names = {archive.name, "package-evidence.json", "SHA256SUMS", FILE_INVENTORY_NAME}
    try:
        entries = list(artifact_directory.iterdir())
    except OSError as error:
        raise SystemExit(f"Cannot inspect downloaded artifact directory: {error}") from error
    if (
        {entry.name for entry in entries} != expected_names
        or any(entry.is_symlink() or not entry.is_file() for entry in entries)
    ):
        raise SystemExit("Artifact directory must contain only the archive, package evidence, SHA256SUMS, and file inventory")
    try:
        verify_checksum(artifact_directory, archive)
        evidence = verify_artifact_evidence(
            artifact_directory / "package-evidence.json", archive, build_sha, rid
        )
    except ValueError as error:
        raise SystemExit(str(error)) from error

    with tempfile.TemporaryDirectory(prefix=f"anything-bridge-macos-{build_sha}-") as temporary:
        extraction_directory = Path(temporary).resolve()
        try:
            extract_bounded(archive, extraction_directory)
            embedded = verify_embedded_evidence(extraction_directory, build_sha, rid)
            verify_artifact_binding(evidence, embedded)
            verify_runtime_config(extraction_directory)
            verify_file_inventory(artifact_directory / FILE_INVENTORY_NAME, extraction_directory)
        except (ValueError, OSError) as error:
            raise SystemExit(str(error)) from error
        executable = extraction_directory / "AnythingBridge.Cli"
        if not executable.is_file() or executable.is_symlink():
            raise SystemExit("Expected the macOS CLI executable at the archive root")
        result = subprocess.run(
            [str(executable), "--help"],
            cwd=extraction_directory,
            env={"PATH": os.defpath, "HOME": str(extraction_directory / "no-home"), "DOTNET_CLI_TELEMETRY_OPTOUT": "1"},
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=30,
            check=False,
        )
        if result.returncode != 0:
            raise SystemExit(f"Packaged CLI --help exited {result.returncode}: {result.stderr}")
        if not result.stdout.startswith("Usage: anything "):
            raise SystemExit(f"Packaged CLI returned unexpected --help output: {result.stdout}")
        verify_cli_version(executable, build_sha, env={"PATH": os.defpath, "HOME": str(extraction_directory / "no-home"), "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
        verify_packaged_trx(executable)
    print(f"Downloaded native macOS {rid} package passed checksum, evidence, bounded extraction, runtime configuration, file inventory, offline --help, exact build identity, and positive and negative TRX checks")


if __name__ == "__main__":
    main()
