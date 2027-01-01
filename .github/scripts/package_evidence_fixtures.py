"""Run tiny offline fixtures for package evidence mismatch handling."""

import hashlib
import json
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import zipfile

from package_evidence import (
    BUILD_METADATA_NAME,
    DEPENDENCY_INVENTORY_NAME,
    DEPENDENCY_MANIFEST_NAME,
    SBOM_NAME,
    dependency_sbom,
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
    write_artifact_evidence,
    write_embedded_evidence,
)
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory, write_file_inventory


def run_runtime_pack_report_fixture() -> None:
    runtime_target = ".NETCoreApp,Version=v10.0/linux-x64"
    dependency_manifest = {
        "runtimeTarget": {"name": runtime_target},
        "targets": {
            runtime_target: {
                "AnythingBridge.Cli/0.0.0": {},
                "Fixture.NuGet/1.2.3": {},
                "runtimepack.Zed.Runtime.osx-arm64/9.0.0": {},
                "runtimepack.Alpha.Runtime.linux-x64/10.0.16": {},
            },
            ".NETCoreApp,Version=v10.0/other-rid": {
                "runtimepack.Unselected/99.99.99": {},
            },
        },
        "libraries": {
            "AnythingBridge.Cli/0.0.0": {"type": "project"},
            "Fixture.NuGet/1.2.3": {"type": "package"},
            "runtimepack.Zed.Runtime.osx-arm64/9.0.0": {"type": "runtimepack"},
            "runtimepack.Alpha.Runtime.linux-x64/10.0.16": {"type": "runtimepack"},
            "runtimepack.Unselected/99.99.99": {"type": "runtimepack"},
        },
    }
    runtime_config = {
        "runtimeOptions": {
            "tfm": "net10.0",
            "includedFrameworks": [
                {"name": "Microsoft.NETCore.App", "version": "10.0.16"},
                {"name": "Microsoft.AspNetCore.App", "version": "10.0.16"},
            ],
        },
    }
    expected = {
        "format": "anything-bridge.runtime-pack-report",
        "schemaVersion": 1,
        "runtimeTarget": runtime_target,
        "runtimePacks": [
            {"name": "runtimepack.Alpha.Runtime.linux-x64", "version": "10.0.16"},
            {"name": "runtimepack.Zed.Runtime.osx-arm64", "version": "9.0.0"},
        ],
        "includedFrameworks": [
            {"name": "Microsoft.AspNetCore.App", "version": "10.0.16"},
            {"name": "Microsoft.NETCore.App", "version": "10.0.16"},
        ],
        "limitations": [
            "These unsigned JSON declarations are not signed proof.",
            "This report is not a full SBOM.",
            "This report does not establish which runtime is installed.",
            "Runtime-pack RID and framework version declarations are not cross-validated.",
            "This report is not a vulnerability or compliance verdict.",
        ],
    }
    report_script = Path(__file__).with_name("package_runtime_report.py")

    def invoke(directory: Path) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(report_script), str(directory)],
            capture_output=True,
            text=True,
            check=False,
        )

    def write_inputs(directory: Path, manifest: dict, config: dict) -> None:
        (directory / "AnythingBridge.Cli.deps.json").write_text(
            json.dumps(manifest), encoding="utf-8"
        )
        (directory / "AnythingBridge.Cli.runtimeconfig.json").write_text(
            json.dumps(config), encoding="utf-8"
        )

    with tempfile.TemporaryDirectory(prefix="anything-bridge-runtime-report-fixture-") as temporary:
        root = Path(temporary)
        write_inputs(root, dependency_manifest, runtime_config)
        first = invoke(root)
        if first.returncode != 0:
            raise SystemExit(f"Runtime-pack report positive fixture failed: {first.stderr.strip()}")
        if json.loads(first.stdout) != expected:
            raise SystemExit("Runtime-pack report did not contain only sorted selected runtime packs and frameworks")
        second = invoke(root)
        if second.returncode != 0 or second.stdout != first.stdout:
            raise SystemExit("Runtime-pack report output was not deterministic")

        # Synthetic stat metadata makes the named/opened and post-read checks
        # deterministic without depending on a platform filesystem race.
        from contextlib import redirect_stdout, redirect_stderr
        from io import StringIO
        from types import SimpleNamespace
        from unittest.mock import patch
        import package_runtime_report

        real_fstat = package_runtime_report.os.fstat
        real_os_lstat = package_runtime_report.os.lstat
        # Windows Python may expose different ctime values through lstat and
        # fstat for the same stable file. Same-API snapshots remain stable.
        def windows_like_fstat(descriptor: int):
            info = real_fstat(descriptor)
            fields = {name: getattr(info, name) for name in (
                "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
            )}
            fields["st_ctime_ns"] += 101
            return SimpleNamespace(**fields)

        def windows_like_lstat(path):
            # Call the captured raw syscall directly. Delegating through the
            # captured Path.lstat can reach the patched os.lstat on Python
            # versions where Path.lstat delegates to os.stat/lstat.
            info = real_os_lstat(path)
            fields = {name: getattr(info, name) for name in (
                "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
            )}
            fields["st_ctime_ns"] += 202
            return SimpleNamespace(**fields)

        def windows_like_os_lstat(path):
            info = real_os_lstat(path)
            fields = {name: getattr(info, name) for name in (
                "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
            )}
            fields["st_ctime_ns"] += 202
            return SimpleNamespace(**fields)

        stdout, stderr = StringIO(), StringIO()
        with patch.object(package_runtime_report.os, "fstat", side_effect=windows_like_fstat), \
                patch.object(package_runtime_report.os, "lstat", side_effect=windows_like_os_lstat), \
                patch.object(Path, "lstat", autospec=True, side_effect=windows_like_lstat), \
                patch.object(package_runtime_report, "_is_windows", return_value=True), \
                redirect_stdout(stdout), redirect_stderr(stderr):
            windows_like_exit = package_runtime_report.main([str(root)])
        if windows_like_exit != 0 or stderr.getvalue() or json.loads(stdout.getvalue()) != expected:
            raise SystemExit(
                "Runtime-pack report rejected stable Windows-like cross-API ctime differences: "
                f"exit={windows_like_exit}, stderr={stderr.getvalue().strip()}"
            )

        def windows_rejection(*, fstat_changes: dict[int, dict[str, int]] | None = None,
                              named_changes: dict[str, int] | None = None,
                              final_named_changes: dict[str, int] | None = None,
                              missing_fstat_ino: int | None = None,
                              missing_named_ino: bool = False,
                              missing_named_dev: bool = False) -> tuple[bool, str]:
            fstat_calls = 0
            path_lstat_calls = 0
            os_lstat_calls = 0

            def fake_fstat(descriptor: int):
                nonlocal fstat_calls
                fstat_calls += 1
                info = real_fstat(descriptor)
                fields = {name: getattr(info, name) for name in (
                    "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
                )}
                fields["st_ctime_ns"] += 101
                fields.update((fstat_changes or {}).get(fstat_calls, {}))
                if fstat_calls == missing_fstat_ino:
                    fields.pop("st_ino")
                return SimpleNamespace(**fields)

            def fake_path_lstat(path):
                nonlocal path_lstat_calls
                path_lstat_calls += 1
                # Keep this synthetic Path.lstat snapshot independent of the
                # separately patched os.lstat wrapper below.
                info = real_os_lstat(path)
                fields = {name: getattr(info, name) for name in (
                    "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
                )}
                fields["st_ctime_ns"] += 202
                if path_lstat_calls == 1:
                    fields.update(named_changes or {})
                    if missing_named_ino:
                        fields.pop("st_ino")
                    if missing_named_dev:
                        fields.pop("st_dev")
                return SimpleNamespace(**fields)

            def fake_os_lstat(path):
                nonlocal os_lstat_calls
                os_lstat_calls += 1
                info = real_os_lstat(path)
                fields = {name: getattr(info, name) for name in (
                    "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns"
                )}
                fields["st_ctime_ns"] += 202
                if os_lstat_calls == 1:
                    fields.update(final_named_changes or {})
                return SimpleNamespace(**fields)

            try:
                with patch.object(package_runtime_report.os, "fstat", side_effect=fake_fstat), \
                        patch.object(package_runtime_report.os, "lstat", side_effect=fake_os_lstat), \
                        patch.object(Path, "lstat", autospec=True, side_effect=fake_path_lstat), \
                        patch.object(package_runtime_report, "_is_windows", return_value=True):
                    package_runtime_report._read_local_json(root, DEPENDENCY_MANIFEST_NAME)
            except ValueError as error:
                message = str(error)
                return True, message
            return False, ""

        if not windows_rejection(fstat_changes={2: {"st_ctime_ns": 999999999999999999}})[0]:
            raise SystemExit("Runtime-pack report accepted changed same-API Windows fstat ctime")
        if not windows_rejection(fstat_changes={1: {"st_ino": 999999999}})[0]:
            raise SystemExit("Runtime-pack report accepted a Windows device/inode replacement")
        if not windows_rejection(final_named_changes={"st_ino": 999999999})[0]:
            raise SystemExit("Runtime-pack report missed a Windows named-file replacement after reading")
        if not windows_rejection(final_named_changes={"st_ctime_ns": 999999999999999999})[0]:
            raise SystemExit("Runtime-pack report accepted changed same-API Windows lstat ctime")
        if not windows_rejection(fstat_changes={1: {"st_mtime_ns": 999999999}})[0]:
            raise SystemExit("Runtime-pack report accepted a Windows cross-API mtime mismatch")
        if not windows_rejection(named_changes={"st_size": 4 * 1024 * 1024 + 1})[0]:
            raise SystemExit("Runtime-pack report accepted oversized Windows metadata")
        if not windows_rejection(named_changes={"st_mode": stat.S_IFLNK | 0o777})[0]:
            raise SystemExit("Runtime-pack report accepted a Windows symlink mode")
        for label, kwargs in (
            ("zero opened inode", {"fstat_changes": {1: {"st_ino": 0}}}),
            ("missing opened inode", {"missing_fstat_ino": 1}),
            ("zero named inode", {"named_changes": {"st_ino": 0}}),
            ("missing named inode", {"missing_named_ino": True}),
            ("missing named device", {"missing_named_dev": True}),
            ("zero named and opened device", {"named_changes": {"st_dev": 0}, "fstat_changes": {1: {"st_dev": 0}}}),
        ):
            rejected, diagnostic = windows_rejection(**kwargs)
            if not rejected or str(root) in diagnostic or "999999999" in diagnostic:
                raise SystemExit(f"Runtime-pack report did not safely reject Windows {label}")

        def mocked_stat_failure(target_call: int, *, windows: bool = False,
                                **changes: int) -> tuple[int, str, str]:
            call_count = 0

            def diagnostic_snapshot(info, ctime: int):
                fields = {name: getattr(info, name) for name in (
                    "st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns"
                )}
                fields["st_ctime_ns"] = ctime
                return fields

            def fake_fstat(descriptor: int):
                nonlocal call_count
                call_count += 1
                fields = diagnostic_snapshot(real_fstat(descriptor), 101)
                if call_count == target_call:
                    fields.update(changes)
                return SimpleNamespace(**fields)

            def fake_named(path):
                # Keep forced POSIX and Windows diagnostics independent of the
                # actual host's cross-API ctime semantics (same-API stable).
                return SimpleNamespace(**diagnostic_snapshot(
                    real_os_lstat(path), 202 if windows else 101))

            stdout, stderr = StringIO(), StringIO()
            with patch.object(package_runtime_report.os, "fstat", side_effect=fake_fstat), \
                    patch.object(package_runtime_report.os, "lstat", side_effect=fake_named), \
                    patch.object(Path, "lstat", autospec=True, side_effect=fake_named), \
                    patch.object(package_runtime_report, "_is_windows", return_value=windows), \
                    redirect_stdout(stdout), redirect_stderr(stderr):
                exit_code = package_runtime_report.main([str(root)])
            return exit_code, stdout.getvalue(), stderr.getvalue()

        synthetic_mtime = 98765432101234567
        before_read = mocked_stat_failure(3, st_mtime_ns=synthetic_mtime)
        expected_environment = (
            f"Python {sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}",
            sys.platform,
        )
        if before_read[0] != 2 or before_read[1]:
            raise SystemExit("Runtime-pack report did not reject a named/opened metadata mismatch cleanly")
        if "AnythingBridge.Cli.runtimeconfig.json" not in before_read[2] or "st_mtime_ns" not in before_read[2]:
            raise SystemExit("Runtime-pack report mismatch diagnostic omitted the differing stat field")
        if any(part not in before_read[2] for part in expected_environment):
            raise SystemExit("Runtime-pack report mismatch diagnostic omitted Python version/platform")
        if str(root.resolve()) in before_read[2] or str(synthetic_mtime) in before_read[2]:
            raise SystemExit("Runtime-pack report mismatch diagnostic exposed a path or stat value")

        synthetic_ctime = 87654321098765432
        after_read = mocked_stat_failure(4, st_ctime_ns=synthetic_ctime)
        if after_read[0] != 2 or after_read[1] or "changed or exceeded its metadata bound while being read" not in after_read[2]:
            raise SystemExit("Runtime-pack report did not reject a post-read metadata change cleanly")
        if str(root.resolve()) in after_read[2] or str(synthetic_ctime) in after_read[2]:
            raise SystemExit("Runtime-pack report post-read rejection exposed a path or stat value")

        no_tuple_difference = mocked_stat_failure(3, st_mode=0)
        if (no_tuple_difference[0] != 2 or no_tuple_difference[1]
                or "no differing tuple fields (other checks failed)" not in no_tuple_difference[2]):
            raise SystemExit("Runtime-pack report did not describe POSIX failure without tuple differences")
        windows_mode_difference = mocked_stat_failure(3, windows=True, st_mode=0)
        if (windows_mode_difference[0] != 2 or windows_mode_difference[1]
                or "differing stat fields: st_mode" not in windows_mode_difference[2]):
            raise SystemExit("Runtime-pack report did not report Windows st_mode tuple difference")

        # A repeated JSON field must not silently replace the selected declaration.
        duplicate = json.dumps(dependency_manifest).replace(
            f'"name": "{runtime_target}"', f'"name": "discarded", "name": "{runtime_target}"'
        )
        (root / DEPENDENCY_MANIFEST_NAME).write_text(duplicate, encoding="utf-8")
        ambiguous = invoke(root)
        if ambiguous.returncode == 0 or ambiguous.stdout:
            raise SystemExit("Runtime-pack report accepted duplicate selected target metadata")

        for nonfinite in (float("nan"), float("inf"), float("-inf")):
            invalid_config = json.loads(json.dumps(runtime_config))
            invalid_config["runtimeOptions"]["configProperties"] = {"invalid": nonfinite}
            write_inputs(root, dependency_manifest, invalid_config)
            invalid_number = invoke(root)
            if invalid_number.returncode != 2 or invalid_number.stdout or "Traceback" in invalid_number.stderr:
                raise SystemExit("Runtime-pack report accepted nonstandard JSON number")

        # Parser recursion limits vary by interpreter; inject the parser error
        # rather than rely on a particular nesting threshold or stack size.
        from contextlib import redirect_stdout, redirect_stderr
        from io import StringIO
        from unittest.mock import patch
        import package_runtime_report
        write_inputs(root, dependency_manifest, runtime_config)
        stdout, stderr = StringIO(), StringIO()
        with patch.object(package_runtime_report.json, "loads", side_effect=RecursionError), \
                redirect_stdout(stdout), redirect_stderr(stderr):
            depth_exit = package_runtime_report.main([str(root)])
        if depth_exit != 2 or stdout.getvalue() or "Traceback" in stderr.getvalue():
            raise SystemExit("Runtime-pack report did not handle parser recursion failure cleanly")

        malformed_manifest = json.loads(json.dumps(dependency_manifest))
        malformed_manifest["targets"][runtime_target].pop("runtimepack.Alpha.Runtime.linux-x64/10.0.16")
        malformed_manifest["libraries"].pop("runtimepack.Alpha.Runtime.linux-x64/10.0.16")
        malformed_manifest["targets"][runtime_target]["runtimepack.Broken"] = {}
        malformed_manifest["libraries"]["runtimepack.Broken"] = {"type": "runtimepack"}
        write_inputs(root, malformed_manifest, runtime_config)
        bad_identity = invoke(root)
        if bad_identity.returncode == 0 or bad_identity.stdout:
            raise SystemExit("Runtime-pack report accepted a selected runtime pack without an id/version pair")

        missing_type = json.loads(json.dumps(dependency_manifest))
        del missing_type["libraries"]["runtimepack.Alpha.Runtime.linux-x64/10.0.16"]["type"]
        write_inputs(root, missing_type, runtime_config)
        bad_type = invoke(root)
        if bad_type.returncode == 0 or bad_type.stdout:
            raise SystemExit("Runtime-pack report accepted missing selected library type metadata")

        missing_target = json.loads(json.dumps(dependency_manifest))
        missing_target["runtimeTarget"]["name"] = ".NETCoreApp,Version=v10.0/missing-rid"
        write_inputs(root, missing_target, runtime_config)
        bad_target = invoke(root)
        if bad_target.returncode == 0 or bad_target.stdout:
            raise SystemExit("Runtime-pack report accepted a missing selected target")

        malformed_config = json.loads(json.dumps(runtime_config))
        malformed_config["runtimeOptions"]["includedFrameworks"][0].pop("version")
        write_inputs(root, dependency_manifest, malformed_config)
        bad_framework = invoke(root)
        if bad_framework.returncode == 0 or bad_framework.stdout:
            raise SystemExit("Runtime-pack report accepted missing included framework version metadata")

        (root / "AnythingBridge.Cli.deps.json").write_text("{", encoding="utf-8")
        malformed_json = invoke(root)
        if malformed_json.returncode == 0 or malformed_json.stdout:
            raise SystemExit("Runtime-pack report accepted malformed dependency JSON")

        with (root / DEPENDENCY_MANIFEST_NAME).open("wb") as oversized:
            oversized.truncate(4 * 1024 * 1024 + 1)
        too_large = invoke(root)
        if too_large.returncode == 0 or too_large.stdout:
            raise SystemExit("Runtime-pack report accepted oversized metadata")
        (root / DEPENDENCY_MANIFEST_NAME).unlink()
        regular = root / "inert-metadata.json"
        regular.write_text(json.dumps(dependency_manifest), encoding="utf-8")
        link = root / DEPENDENCY_MANIFEST_NAME
        try:
            link.symlink_to(regular)
        except (OSError, NotImplementedError):
            pass
        else:
            symlink = invoke(root)
            if symlink.returncode == 0 or symlink.stdout:
                raise SystemExit("Runtime-pack report accepted a symbolic link")
            link.unlink()
        missing_file = invoke(root)
        if missing_file.returncode == 0 or missing_file.stdout:
            raise SystemExit("Runtime-pack report accepted a missing dependency JSON file")
    print("Offline selected runtime-pack report and malformed metadata fixtures passed")


def _read_flat_json_members(zipped: zipfile.ZipFile, expected_names: set[str]) -> dict[str, bytes]:
    names = zipped.namelist()
    if (
        len(names) != len(expected_names)
        or set(names) != expected_names
        or any("/" in name or "\\" in name for name in names)
    ):
        raise SystemExit("Fixture ZIP did not contain the expected flat JSON members")
    if zipped.testzip() is not None:
        raise SystemExit("Fixture ZIP contained a corrupt JSON member")

    members = {}
    for name in sorted(expected_names):
        payload = zipped.read(name)
        try:
            value = json.loads(payload.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as error:
            raise SystemExit(f"Fixture ZIP member {name} was not readable UTF-8 JSON") from error
        if not isinstance(value, dict):
            raise SystemExit(f"Fixture ZIP member {name} was not a JSON object")
        members[name] = payload
    return members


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
                ".NETCoreApp,Version=v10.0/other-rid": {
                    "Unselected.Package/8.8.8": {"runtime": {"other.dll": {}}},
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

        expected_sbom = dependency_sbom(package_directory, commit, runtime_identifier)
        if expected_sbom != dependency_sbom(package_directory, commit, runtime_identifier):
            raise SystemExit("CycloneDX output was not deterministic")
        components = expected_sbom.get("components")
        if (expected_sbom.get("bomFormat") != "CycloneDX" or expected_sbom.get("specVersion") != "1.6"
                or not isinstance(components, list) or [item["name"] for item in components] != ["Fixture.Package"]
                or components[0].get("version") != "1.2.3"):
            raise SystemExit("CycloneDX fixture did not describe the exact selected package")
        if expected_sbom["metadata"]["properties"] != [
            {"name": "anything-bridge:build-commit", "value": commit},
            {"name": "anything-bridge:runtime-identifier", "value": runtime_identifier},
            {"name": "anything-bridge:runtime-target", "value": runtime_target},
        ]:
            raise SystemExit("CycloneDX metadata did not bind the expected build and runtime")

        # A version containing build metadata must be percent encoded in the PURL,
        # while the component version itself remains literal.
        alternate_manifest = json.loads(json.dumps(dependency_manifest))
        target_libraries = alternate_manifest["targets"][runtime_target]
        target_libraries["Fixture.Package/1.2.3+build.7"] = target_libraries.pop("Fixture.Package/1.2.3")
        alternate_manifest["libraries"]["Fixture.Package/1.2.3+build.7"] = alternate_manifest["libraries"].pop("Fixture.Package/1.2.3")
        alternate_dir = package_directory / "purl-encoding"
        alternate_dir.mkdir()
        (alternate_dir / DEPENDENCY_MANIFEST_NAME).write_text(json.dumps(alternate_manifest), encoding="utf-8")
        escaped = dependency_sbom(alternate_dir, commit, runtime_identifier)["components"][0]
        if escaped["version"] != "1.2.3+build.7" or escaped["purl"] != "pkg:nuget/Fixture.Package@1.2.3%2Bbuild.7":
            raise SystemExit("CycloneDX PURL did not percent encode build metadata")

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

        expected_members = {
            BUILD_METADATA_NAME,
            DEPENDENCY_INVENTORY_NAME,
            DEPENDENCY_MANIFEST_NAME,
            SBOM_NAME,
        }
        positive_extracted_directory = package_directory / "positive-extracted"
        with zipfile.ZipFile(archive, "r") as zipped:
            positive_members = _read_flat_json_members(zipped, expected_members)
        positive_extracted_directory.mkdir()
        for name, payload in positive_members.items():
            (positive_extracted_directory / name).write_bytes(payload)
        embedded_from_zip = verify_embedded_evidence(
            positive_extracted_directory, commit, runtime_identifier
        )
        verify_artifact_binding(verified, embedded_from_zip)

        missing_sbom_directory = package_directory / "missing-sbom"
        missing_sbom_directory.mkdir()
        for name, payload in positive_members.items():
            if name != SBOM_NAME:
                (missing_sbom_directory / name).write_bytes(payload)
        try:
            verify_embedded_evidence(missing_sbom_directory, commit, runtime_identifier)
        except ValueError:
            pass
        else:
            raise SystemExit("Missing CycloneDX SBOM was accepted")

        wrong_sidecar = dict(verified)
        wrong_sidecar["sbom"] = {"file": SBOM_NAME, "sha256": "0" * 64}
        try:
            verify_artifact_binding(wrong_sidecar, embedded_from_zip)
        except ValueError:
            pass
        else:
            raise SystemExit("Package evidence with a wrong SBOM hash was accepted")

        malformed_sidecar_path = package_directory / "malformed-sbom-evidence.json"
        malformed_sidecar = dict(verified)
        malformed_sidecar["sbom"] = {"file": SBOM_NAME, "sha256": 123}
        malformed_sidecar_path.write_text(json.dumps(malformed_sidecar), encoding="utf-8")
        try:
            verify_artifact_evidence(malformed_sidecar_path, archive, commit, runtime_identifier)
        except ValueError:
            pass
        else:
            raise SystemExit("Non-string CycloneDX hash was accepted")

        legacy_sidecar_path = package_directory / "legacy-package-evidence.json"
        legacy_sidecar = json.loads(evidence_path.read_text(encoding="utf-8"))
        legacy_sidecar["schemaVersion"] = 1
        legacy_sidecar_path.write_text(json.dumps(legacy_sidecar), encoding="utf-8")
        try:
            verify_artifact_evidence(legacy_sidecar_path, archive, commit, runtime_identifier)
        except ValueError:
            pass
        else:
            raise SystemExit("Version 1 package evidence without SBOM binding was accepted")

        # An attacker can rewrite unsigned embedded metadata alongside the SBOM;
        # the artifact sidecar must still pin the exact SBOM bytes.
        attacked_directory = package_directory / "attacked-extracted"
        attacked_directory.mkdir()
        for name, payload in positive_members.items():
            (attacked_directory / name).write_bytes(payload)
        attacked_sbom = json.loads((attacked_directory / SBOM_NAME).read_text(encoding="utf-8"))
        attacked_sbom["components"][0]["version"] = "9.9.9"
        (attacked_directory / SBOM_NAME).write_text(json.dumps(attacked_sbom), encoding="utf-8")
        attacked_metadata_path = attacked_directory / BUILD_METADATA_NAME
        attacked_metadata = json.loads(attacked_metadata_path.read_text(encoding="utf-8"))
        attacked_metadata["sbom"]["sha256"] = hashlib.sha256(
            (attacked_directory / SBOM_NAME).read_bytes()
        ).hexdigest()
        attacked_metadata_path.write_text(json.dumps(attacked_metadata), encoding="utf-8")
        try:
            verify_embedded_evidence(attacked_directory, commit, runtime_identifier)
            verify_artifact_binding(verified, verify_embedded_evidence(attacked_directory, commit, runtime_identifier))
        except ValueError:
            pass
        else:
            raise SystemExit("Updated unsigned metadata hash accepted a modified SBOM")
        print("Offline SBOM metadata and sidecar mismatch fixture passed")
        print("Offline intact ZIP embedded evidence and binding fixture passed")

        mismatched_archive = package_directory / "dependency-inventory-mismatch.zip"
        mismatched_extracted_directory = package_directory / "mismatched-extracted"
        mismatched_inventory = json.loads(positive_members[DEPENDENCY_INVENTORY_NAME])
        packages = mismatched_inventory.get("packages")
        if not isinstance(packages, list) or len(packages) != 1:
            raise SystemExit("Mismatch fixture did not have exactly one dependency package")
        if packages[0].get("version") != "1.2.3":
            raise SystemExit("Mismatch fixture did not start with the expected dependency version")
        packages[0]["version"] = "9.9.9"
        mismatched_inventory_bytes = (
            json.dumps(mismatched_inventory, ensure_ascii=False, indent=2, sort_keys=True) + "\n"
        ).encode("utf-8")
        with zipfile.ZipFile(archive, "r") as source, zipfile.ZipFile(mismatched_archive, "w") as target:
            for name in sorted(expected_members):
                payload = (
                    mismatched_inventory_bytes
                    if name == DEPENDENCY_INVENTORY_NAME
                    else source.read(name)
                )
                target.writestr(name, payload)

        with zipfile.ZipFile(mismatched_archive, "r") as zipped:
            mismatched_members = _read_flat_json_members(zipped, expected_members)
        mismatched_extracted_directory.mkdir()
        for name, payload in mismatched_members.items():
            (mismatched_extracted_directory / name).write_bytes(payload)
        extracted_packages = json.loads(
            (mismatched_extracted_directory / DEPENDENCY_INVENTORY_NAME).read_text(encoding="utf-8")
        )["packages"]
        if extracted_packages[0]["version"] != "9.9.9":
            raise SystemExit("Mismatch fixture did not extract the changed dependency version")
        try:
            verify_embedded_evidence(mismatched_extracted_directory, commit, runtime_identifier)
        except ValueError as error:
            if str(error) != "Embedded dependency inventory does not match the extracted dependency manifest":
                raise SystemExit(f"ZIP inventory mismatch failed for an unexpected reason: {error}") from error
            print("Offline ZIP inventory-vs-manifest mismatch fixture passed")
        else:
            raise SystemExit("ZIP dependency inventory mismatch was not rejected")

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


def run_offline_file_inventory_fixture() -> None:
    expected_files = [
        {"path": "AnythingBridge.Cli.deps.json", "sizeBytes": 13, "sha256": "9a7c98f29f5907860bd09f2b9aecf45da825ee834e7fefb32ac1b4ddc7975d4e"},
        {"path": "AnythingBridge.Cli.runtimeconfig.json", "sizeBytes": 23, "sha256": "159a36762e5de3ce4b17c58cfa80d732fcbad91b8b5689d89c6e5cb8ef38ec42"},
        {"path": "runtimes/win-x64/native/fixture.bin", "sizeBytes": 14, "sha256": "6f1df20bf31a9f51f8e9e29fba0ae257a9f1dac91c3f5150ad0b57d1c7225ebb"},
    ]
    file_payloads = {
        "AnythingBridge.Cli.deps.json": b"deps-fixture\n",
        "AnythingBridge.Cli.runtimeconfig.json": b"runtime-config-fixture\n",
        "runtimes/win-x64/native/fixture.bin": b"native\x00payload",
    }

    with tempfile.TemporaryDirectory(prefix="anything-bridge-file-inventory-fixture-") as temporary:
        root = Path(temporary)
        package_directory = root / "publish"
        artifact_directory = root / "artifacts"
        package_directory.mkdir()
        artifact_directory.mkdir()
        for relative_path, payload in file_payloads.items():
            path = package_directory / Path(relative_path)
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(payload)

        sidecar_path = artifact_directory / FILE_INVENTORY_NAME
        written = write_file_inventory(package_directory, sidecar_path)
        if written != expected_files or json.loads(sidecar_path.read_text(encoding="utf-8")) != expected_files:
            raise SystemExit("Generated physical file inventory did not match the immutable fixture")
        verify_file_inventory(sidecar_path, package_directory)
        print("Offline intact physical file inventory fixture passed")
        for bad_digest in ("", "A" * 64, "z" * 64, 123, None):
            malformed = [dict(record) for record in expected_files]
            malformed[0]["sha256"] = bad_digest
            sidecar_path.write_text(json.dumps(malformed), encoding="utf-8")
            try:
                verify_file_inventory(sidecar_path, package_directory)
            except ValueError as error:
                if "SHA-256" not in str(error):
                    raise
            else:
                raise SystemExit("Malformed physical file digest was not rejected")
        legacy = [{"path": record["path"], "sizeBytes": record["sizeBytes"]} for record in expected_files]
        sidecar_path.write_text(json.dumps(legacy), encoding="utf-8")
        try:
            verify_file_inventory(sidecar_path, package_directory)
        except ValueError as error:
            if "sha256" not in str(error):
                raise
        else:
            raise SystemExit("Legacy size-only inventory was not rejected")
        sidecar_path.write_text(json.dumps(expected_files), encoding="utf-8")

        mismatch_cases = (
            ("missing", {"remove": "AnythingBridge.Cli.runtimeconfig.json"}),
            ("extra", {"add": ("extra.json", b"extra")}),
            ("different size", {"replace": ("AnythingBridge.Cli.deps.json", b"different-length")}),
            ("same-size changed bytes", {"replace": ("AnythingBridge.Cli.deps.json", b"DEPS-fixture\n")}),
        )
        for label, mutation in mismatch_cases:
            extracted_directory = root / f"extracted-{label.replace(' ', '-')}"
            extracted_directory.mkdir()
            for relative_path, payload in file_payloads.items():
                path = extracted_directory / Path(relative_path)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(payload)

            if "remove" in mutation:
                (extracted_directory / mutation["remove"]).unlink()
            if "add" in mutation:
                relative_path, payload = mutation["add"]
                (extracted_directory / relative_path).write_bytes(payload)
            if "replace" in mutation:
                relative_path, payload = mutation["replace"]
                (extracted_directory / relative_path).write_bytes(payload)
            try:
                verify_file_inventory(sidecar_path, extracted_directory)
            except ValueError as error:
                if str(error) != "Extracted package file inventory does not match the expected sidecar":
                    raise SystemExit(f"Physical file inventory {label} case failed unexpectedly: {error}") from error
            else:
                raise SystemExit(f"Physical file inventory {label} case was not rejected")
            print(f"Offline physical file inventory {label} fixture passed")


if __name__ == "__main__":
    run_runtime_pack_report_fixture()
    run_offline_mismatch_fixture()
    run_offline_file_inventory_fixture()
