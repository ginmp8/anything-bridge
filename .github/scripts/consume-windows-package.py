"""Verify and run the Windows package downloaded from the build matrix."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile
import zipfile

from package_cli_identity import verify_cli_version
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
)
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory


def fail(message: str) -> None:
    raise SystemExit(message)


parser = argparse.ArgumentParser()
parser.add_argument("artifact_directory", type=Path)
arguments = parser.parse_args()

build_sha = os.environ.get("BUILD_SHA", "")
if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
    fail("BUILD_SHA must be the 40-character lowercase SHA for this workflow run")

artifact_directory = arguments.artifact_directory.resolve(strict=True)
archive_name = f"anything-bridge-win-x64-{build_sha}.zip"
checksum_lines = (artifact_directory / "SHA256SUMS").read_text(encoding="ascii").splitlines()
if len(checksum_lines) != 1:
    fail("Expected exactly one checksum entry")
checksum_match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9._-]+)", checksum_lines[0])
if checksum_match is None or checksum_match.group(2) != archive_name:
    fail(f"Checksum entry must name {archive_name}")

archive = artifact_directory / archive_name
digest = hashlib.sha256()
with archive.open("rb") as stream:
    while chunk := stream.read(1024 * 1024):
        digest.update(chunk)
if digest.hexdigest() != checksum_match.group(1):
    fail("Windows package checksum verification failed")

try:
    artifact_evidence = verify_artifact_evidence(
        artifact_directory / "package-evidence.json", archive, build_sha, "win-x64"
    )
except ValueError as error:
    fail(str(error))

with tempfile.TemporaryDirectory(prefix=f"anything-bridge-{build_sha}-") as temporary:
    extraction_directory = Path(temporary).resolve()
    with zipfile.ZipFile(archive) as package:
        for member in package.infolist():
            member_path = Path(member.filename)
            if member_path.is_absolute() or ".." in member_path.parts:
                fail(f"Unsafe archive member path: {member.filename}")
            if stat.S_ISLNK(member.external_attr >> 16):
                fail(f"Symbolic links are not accepted in the package: {member.filename}")
            target = (extraction_directory / member_path).resolve()
            if not target.is_relative_to(extraction_directory):
                fail(f"Archive member escapes the extraction directory: {member.filename}")
        package.extractall(extraction_directory)

    try:
        embedded_evidence = verify_embedded_evidence(extraction_directory, build_sha, "win-x64")
        verify_artifact_binding(artifact_evidence, embedded_evidence)
        verify_file_inventory(artifact_directory / FILE_INVENTORY_NAME, extraction_directory)
    except ValueError as error:
        fail(str(error))

    executable = extraction_directory / "AnythingBridge.Cli.exe"
    runtime_config = extraction_directory / "AnythingBridge.Cli.runtimeconfig.json"
    if not executable.is_file() or not runtime_config.is_file():
        fail("Expected the CLI executable and runtime configuration at the archive root")
    runtime_options = json.loads(runtime_config.read_text(encoding="utf-8"))["runtimeOptions"]
    if not runtime_options.get("includedFrameworks"):
        fail("Downloaded executable does not include a self-contained runtime")

    result = subprocess.run(
        [str(executable), "--help"],
        cwd=extraction_directory,
        capture_output=True,
        text=True,
        timeout=30,
        check=False,
    )
    if result.returncode != 0:
        fail(f"Packaged CLI --help exited {result.returncode}: {result.stderr}")
    if not result.stdout.startswith("Usage: anything "):
        fail(f"Packaged CLI returned unexpected --help output: {result.stdout}")
    verify_cli_version(executable, build_sha)

print("Downloaded Windows x64 package passed checksum, metadata, dependency inventory, extracted file inventory, and offline --help and exact build identity smoke checks")
