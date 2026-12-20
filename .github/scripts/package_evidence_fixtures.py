"""Run tiny offline fixtures for package evidence mismatch handling."""

import json
from pathlib import Path
import tempfile
import zipfile

from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
    write_artifact_evidence,
    write_embedded_evidence,
)


def run_offline_mismatch_fixture() -> None:
    commit = "a" * 40
    runtime_identifier = "win-x64"
    runtime_target = ".NETCoreApp,Version=v10.0/win-x64"
    with tempfile.TemporaryDirectory(prefix="anything-bridge-evidence-fixture-") as temporary:
        package_directory = Path(temporary)
        dependency_manifest = {
            "runtimeTarget": {"name": runtime_target},
            "targets": {
                runtime_target: {
                    "AnythingBridge.Cli/0.0.0": {"runtime": {"AnythingBridge.Cli.dll": {}}},
                    "Fixture.Package/1.2.3": {"runtime": {"lib/net10.0/Fixture.Package.dll": {}}},
                },
            },
            "libraries": {
                "AnythingBridge.Cli/0.0.0": {"type": "project"},
                "Fixture.Package/1.2.3": {"type": "package"},
            },
        }
        (package_directory / "AnythingBridge.Cli.deps.json").write_text(
            json.dumps(dependency_manifest), encoding="utf-8"
        )

        write_embedded_evidence(package_directory, commit, runtime_identifier)
        embedded = verify_embedded_evidence(package_directory, commit, runtime_identifier)
        archive = package_directory / "fixture.zip"
        with zipfile.ZipFile(archive, "w") as zipped:
            for file in sorted(package_directory.glob("*.json")):
                zipped.write(file, file.name)
        evidence_path = write_artifact_evidence(
            package_directory, archive, package_directory, commit, runtime_identifier,
        )
        verified = verify_artifact_evidence(evidence_path, archive, commit, runtime_identifier)
        verify_artifact_binding(verified, embedded)
        try:
            verify_artifact_evidence(evidence_path, archive, "b" * 40, runtime_identifier)
        except ValueError as error:
            if "expected commit" not in str(error):
                raise
        else:
            raise SystemExit("Evidence from the wrong build commit was not rejected")
        with zipfile.ZipFile(archive, "a") as zipped:
            zipped.writestr("other.txt", "Different archive bytes")
        try:
            verify_artifact_evidence(evidence_path, archive, commit, runtime_identifier)
        except ValueError as error:
            if "downloaded archive" not in str(error):
                raise
        else:
            raise SystemExit("Evidence from different archive bytes was not rejected")

        inventory_path = package_directory / "anything-bridge.dependency-inventory.json"
        inventory = json.loads(inventory_path.read_text(encoding="utf-8"))
        inventory["packages"][0]["version"] = "9.9.9"
        inventory_path.write_text(json.dumps(inventory), encoding="utf-8")
        try:
            verify_embedded_evidence(package_directory, commit, runtime_identifier)
        except ValueError as error:
            if "extracted dependency manifest" not in str(error):
                raise
            print("Offline package evidence mismatch fixture passed")
            return
        raise SystemExit("Offline dependency inventory mismatch was not rejected")


if __name__ == "__main__":
    run_offline_mismatch_fixture()
