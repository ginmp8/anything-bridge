"""Verify and run the exact Linux x64 package downloaded from this workflow run."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from linux_package_archive import extract_bounded
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
)
from linux_package_fixtures import run_linux_package_fixtures
from package_checksum import verify_checksum


def fail(message: str) -> None:
    raise SystemExit(message)


def verify_runtime_config(package_directory: Path) -> None:
    path = package_directory / "AnythingBridge.Cli.runtimeconfig.json"
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError("Cannot read self-contained runtime configuration") from error
    if not isinstance(value, dict) or set(value) != {"runtimeOptions"}:
        raise ValueError("Unexpected runtime configuration structure")
    options = value["runtimeOptions"]
    if (
        not isinstance(options, dict)
        or not {"tfm", "includedFrameworks"}.issubset(options)
        or not set(options).issubset({"tfm", "includedFrameworks", "configProperties"})
    ):
        raise ValueError("Runtime configuration is not the expected self-contained .NET configuration")
    if options.get("tfm") != "net10.0":
        raise ValueError("Runtime configuration does not target net10.0")
    included = options.get("includedFrameworks")
    if not isinstance(included, list) or not included:
        raise ValueError("Downloaded executable does not declare an included self-contained runtime")
    if "configProperties" in options and not isinstance(options["configProperties"], dict):
        raise ValueError("Runtime configuration contains malformed configProperties")
    if any(
        not isinstance(item, dict)
        or set(item) != {"name", "version"}
        or not isinstance(item["name"], str)
        or not isinstance(item["version"], str)
        for item in included
    ):
        raise ValueError("Runtime configuration contains malformed included framework metadata")


def main() -> None:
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
    expected_names = {archive.name, "package-evidence.json", "SHA256SUMS"}
    try:
        entries = list(artifact_directory.iterdir())
    except OSError as error:
        fail(f"Cannot inspect downloaded artifact directory: {error}")
    if (
        {entry.name for entry in entries} != expected_names
        or any(entry.is_symlink() or not entry.is_file() for entry in entries)
    ):
        fail("Artifact directory must contain only the archive, package evidence, and SHA256SUMS")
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

    print("Downloaded Linux x64 package passed checksum, metadata, embedded evidence, bounded extraction, self-contained runtime configuration, and offline --help checks")


if __name__ == "__main__":
    main()
