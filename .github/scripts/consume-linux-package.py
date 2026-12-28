"""Verify and run the exact Linux x64 package downloaded from this workflow run."""

import argparse
import os
from pathlib import Path
import re
import subprocess
import tempfile

from linux_package_archive import extract_bounded
from package_cli_identity import verify_cli_version
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
)
from linux_package_fixtures import run_linux_package_fixtures
from package_checksum import verify_checksum
from package_runtime_config import verify_runtime_config
from package_trx_acceptance import verify_packaged_trx
from package_trx_acceptance_fixtures import run_package_trx_acceptance_fixtures


def fail(message: str) -> None:
    raise SystemExit(message)


def main() -> None:
    run_package_trx_acceptance_fixtures()
    run_linux_package_fixtures()
    parser = argparse.ArgumentParser()
    parser.add_argument("artifact_directory", type=Path)
    arguments = parser.parse_args()

    build_sha = os.environ.get("BUILD_SHA", "")
    if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
        fail("BUILD_SHA must be the 40-character lowercase SHA for this workflow run")
    artifact_directory = arguments.artifact_directory.resolve(strict=True)
    if not artifact_directory.is_dir():
        fail("Artifact path must be a directory")
    archive = artifact_directory / f"anything-bridge-linux-x64-{build_sha}.tar.gz"
    expected_names = {archive.name, "package-evidence.json", "SHA256SUMS", FILE_INVENTORY_NAME}
    try:
        entries = list(artifact_directory.iterdir())
    except OSError as error:
        fail(f"Cannot inspect downloaded artifact directory: {error}")
    if (
        {entry.name for entry in entries} != expected_names
        or any(entry.is_symlink() or not entry.is_file() for entry in entries)
    ):
        fail("Artifact directory must contain only the archive, package evidence, SHA256SUMS, and file inventory")
    try:
        verify_checksum(artifact_directory, archive)
        evidence = verify_artifact_evidence(
            artifact_directory / "package-evidence.json", archive, build_sha, "linux-x64"
        )
    except ValueError as error:
        fail(str(error))

    with tempfile.TemporaryDirectory(prefix=f"anything-bridge-linux-{build_sha}-") as temporary:
        extraction_directory = Path(temporary).resolve()
        try:
            extract_bounded(archive, extraction_directory)
            embedded = verify_embedded_evidence(extraction_directory, build_sha, "linux-x64")
            verify_artifact_binding(evidence, embedded)
            verify_runtime_config(extraction_directory)
            verify_file_inventory(artifact_directory / FILE_INVENTORY_NAME, extraction_directory)
        except (ValueError, OSError) as error:
            fail(str(error))

        executable = extraction_directory / "AnythingBridge.Cli"
        if not executable.is_file() or executable.is_symlink():
            fail("Expected the Linux CLI executable at the archive root")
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
            fail(f"Packaged CLI --help exited {result.returncode}: {result.stderr}")
        if not result.stdout.startswith("Usage: anything "):
            fail(f"Packaged CLI returned unexpected --help output: {result.stdout}")
        verify_cli_version(executable, build_sha, env={"PATH": os.defpath, "HOME": str(extraction_directory / "no-home"), "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
        verify_packaged_trx(executable)

    print("Downloaded Linux x64 package passed checksum, metadata, embedded evidence, bounded extraction, self-contained runtime configuration, file inventory, offline --help, exact build identity, and positive and negative TRX checks")


if __name__ == "__main__":
    main()
