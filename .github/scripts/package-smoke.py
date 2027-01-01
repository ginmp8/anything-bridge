"""Package a native CI build and check its offline help after extraction."""

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from package_evidence import verify_embedded_evidence, write_artifact_evidence, write_embedded_evidence
from package_evidence_fixtures import run_offline_file_inventory_fixture, run_offline_mismatch_fixture, run_runtime_pack_report_fixture
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory, write_file_inventory
from package_cli_identity import verify_cli_version
from package_cli_identity_fixtures import run_identity_fixtures
from package_dotnet_inventory_witness import run_dotnet_inventory_fixtures, run_dotnet_inventory_witness

run_identity_fixtures()
run_offline_mismatch_fixture()
run_offline_file_inventory_fixture()
run_runtime_pack_report_fixture()
run_dotnet_inventory_fixtures()

project = Path("src/AnythingBridge.Cli")
rid = subprocess.check_output(
    ["dotnet", "msbuild", project, "-getProperty:NETCoreSdkRuntimeIdentifier"],
    text=True,
).strip()
if rid not in {"win-x64", "linux-x64", "osx-arm64", "osx-x64"}:
    raise SystemExit(f"Unsupported SDK runtime identifier: {rid}")

commit = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
destination = Path("artifacts")
destination.mkdir()
with tempfile.TemporaryDirectory() as temporary:
    root = Path(temporary)
    # Require the same locked packages with zero RID-specific additions.
    lock = json.loads((project / "packages.lock.json").read_text(encoding="utf-8"))
    lock["dependencies"].setdefault(f"net10.0/{rid}", {})
    lock_path = root / "packages.lock.json"
    lock_path.write_text(json.dumps(lock), encoding="utf-8")
    subprocess.run([
        "dotnet", "restore", project, "-r", rid, "--locked-mode",
        "-p:SelfContained=true", f"-p:NuGetLockFilePath={lock_path}",
    ], check=True)
    output = root / "publish"
    subprocess.run([
        "dotnet", "publish", project, "-r", rid, "--self-contained",
        "--no-restore", "-c", "Release", "-o", output, f"-p:AnythingBridgeBuildCommit={commit}",
    ], check=True)

    # Generate evidence from the exact published dependency manifest before
    # archiving, so it is included in the package that is subsequently extracted.
    write_embedded_evidence(output, commit, rid)
    # The sidecar describes every file in the final package staging tree, including
    # the dependency and build evidence written above. It stays outside the archive.
    windows = rid == "win-x64"
    write_file_inventory(output, destination / FILE_INVENTORY_NAME)
    archive = Path(shutil.make_archive(
        str(destination / f"anything-bridge-{rid}-{commit}"),
        "zip" if windows else "gztar", output,
    ))
    fixture = root / "fixture"
    shutil.unpack_archive(archive, fixture)
    verify_embedded_evidence(fixture, commit, rid)
    verify_file_inventory(destination / FILE_INVENTORY_NAME, fixture)
    runtime = json.loads((fixture / "AnythingBridge.Cli.runtimeconfig.json").read_text())
    if not runtime["runtimeOptions"].get("includedFrameworks"):
        raise SystemExit("Expected a self-contained runtime")
    cli = fixture / ("AnythingBridge.Cli.exe" if windows else "AnythingBridge.Cli")
    help_text = subprocess.check_output([cli, "--help"], cwd=fixture, text=True, timeout=30)
    if not help_text.startswith("Usage: anything "):
        raise SystemExit("Unexpected CLI help")
    verify_cli_version(cli, commit)
    run_dotnet_inventory_witness(cli)

    with archive.open("rb") as stream:
        checksum = hashlib.sha256()
        while chunk := stream.read(1024 * 1024):
            checksum.update(chunk)
    write_artifact_evidence(destination, archive, fixture, commit, rid)
    (destination / "SHA256SUMS").write_text(f"{checksum.hexdigest()}  {archive.name}\n", encoding="ascii")
