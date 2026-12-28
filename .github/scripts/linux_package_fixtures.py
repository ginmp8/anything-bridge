"""Deterministic inert fixtures for Linux package validation boundaries."""

from __future__ import annotations

import hashlib
import io
import json
import os
from pathlib import Path
import tarfile
import shutil
import stat
import subprocess
import sys
import tempfile
from unittest.mock import patch

from linux_package_archive import extract_bounded
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
    write_artifact_evidence,
    write_embedded_evidence,
)
from package_checksum import verify_checksum
from package_file_inventory import FILE_INVENTORY_NAME, write_file_inventory
from linux_package_staging import recheck_staged_package, stage_package

COMMIT = "a" * 40


def _archive(path: Path, entries: list[tuple[str, bytes | None, str, int]]) -> None:
    with tarfile.open(path, "w:gz") as archive:
        for name, payload, kind, mode in entries:
            info = tarfile.TarInfo(name)
            info.mode = mode
            if kind == "file":
                assert payload is not None
                info.size = len(payload)
                archive.addfile(info, io.BytesIO(payload))
            elif kind == "directory":
                info.type = tarfile.DIRTYPE
                archive.addfile(info)
            elif kind == "symlink":
                info.type = tarfile.SYMTYPE
                info.linkname = "target"
                archive.addfile(info)
            elif kind == "hardlink":
                info.type = tarfile.LNKTYPE
                info.linkname = "safe"
                archive.addfile(info)
            elif kind == "fifo":
                info.type = tarfile.FIFOTYPE
                archive.addfile(info)


def _reject(root: Path, label: str, entries: list[tuple[str, bytes | None, str, int]]) -> None:
    archive = root / f"{label}.tar.gz"
    destination = root / f"out-{label}"
    destination.mkdir()
    _archive(archive, entries)
    try:
        extract_bounded(archive, destination)
    except ValueError:
        if any(destination.iterdir()):
            raise SystemExit(f"Rejected {label} archive wrote files before validation completed")
        return
    raise SystemExit(f"Unsafe {label} archive was accepted")


def run_two_build_side_by_side_fixture(root: Path) -> None:
    """TEST-ONLY inert side-by-side stage, recheck, pairing, and rollback fixture."""
    fixture_root = root / "two-build-side-by-side"
    fixture_root.mkdir()
    commit_a = "1" * 40
    commit_b = "2" * 40
    if commit_a == commit_b:
        raise SystemExit("Side-by-side fixture commits must be distinct")

    runtime_target = ".NETCoreApp,Version=v10.0/linux-x64"

    def make_artifacts(label: str, commit: str, payload: bytes) -> Path:
        artifact_directory = fixture_root / f"artifacts-{label}"
        package = fixture_root / f"package-{label}"
        artifact_directory.mkdir()
        package.mkdir()
        manifest = {
            "runtimeTarget": {"name": runtime_target},
            "targets": {runtime_target: {"Fixture/1.0.0": {"runtime": {}}}},
            "libraries": {"Fixture/1.0.0": {"type": "package"}},
        }
        (package / "AnythingBridge.Cli.deps.json").write_text(json.dumps(manifest), encoding="utf-8")
        write_embedded_evidence(package, commit, "linux-x64")
        (package / "AnythingBridge.Cli.runtimeconfig.json").write_text(
            json.dumps({"runtimeOptions": {
                "tfm": "net10.0",
                "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "10.0.0"}],
            }}),
            encoding="utf-8",
        )
        executable = package / "AnythingBridge.Cli"
        executable.write_bytes(payload)
        executable.chmod(0o755)
        archive = artifact_directory / f"anything-bridge-linux-x64-{commit}.tar.gz"
        _archive(archive, [(path.name, path.read_bytes(), "file", 0o755 if path.name == executable.name else 0o644)
                           for path in sorted(package.iterdir())])
        write_artifact_evidence(artifact_directory, archive, package, commit, "linux-x64")
        write_file_inventory(package, artifact_directory / FILE_INVENTORY_NAME)
        (artifact_directory / "SHA256SUMS").write_text(
            f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n", encoding="ascii"
        )
        return artifact_directory

    def snapshot(directory: Path) -> dict[str, tuple]:
        result: dict[str, tuple] = {}
        for path in [directory, *sorted(directory.rglob("*"))]:
            relative = "." if path == directory else path.relative_to(directory).as_posix()
            info = path.lstat()
            mode = stat.S_IMODE(info.st_mode)
            if stat.S_ISDIR(info.st_mode):
                result[relative] = ("directory", mode)
            elif stat.S_ISREG(info.st_mode):
                result[relative] = ("file", mode, path.read_bytes())
            else:
                raise SystemExit(f"Unexpected special file in side-by-side fixture: {path}")
        return result

    def require_recheck_failure(label: str, artifact_directory: Path, commit: str, stage: Path) -> None:
        try:
            recheck_staged_package(artifact_directory, commit, stage)
        except (OSError, RuntimeError, ValueError):
            return
        raise SystemExit(f"{label} side-by-side candidate passed package recheck")

    payload_a = b"A" * 128
    payload_b = b"B" * 128
    artifacts_a = make_artifacts("a", commit_a, payload_a)
    artifacts_b = make_artifacts("b", commit_b, payload_b)
    if (artifacts_a / f"anything-bridge-linux-x64-{commit_a}.tar.gz").read_bytes() == (
        artifacts_b / f"anything-bridge-linux-x64-{commit_b}.tar.gz"
    ).read_bytes():
        raise SystemExit("Distinct synthetic build inputs produced identical archives")

    private_parent = fixture_root / "private-stages"
    private_parent.mkdir(mode=0o700)
    private_parent.chmod(0o700)
    stage_a = private_parent / "stage-a"
    stage_b = private_parent / "stage-b"
    initial_artifacts_a = snapshot(artifacts_a)
    initial_artifacts_b = snapshot(artifacts_b)

    def run_cli(script: str, *arguments: Path | str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(Path(__file__).with_name(script)), *(str(argument) for argument in arguments)],
            capture_output=True,
            text=True,
            check=False,
        )

    def require_cli_success(
        label: str,
        result: subprocess.CompletedProcess[str],
        first_line: str,
        commit: str,
    ) -> None:
        identity_line = (
            f"Unsigned consistency verified for build {commit} on linux-x64; "
            "this does not authenticate the publisher or establish a release."
        )
        if result.returncode != 0 or result.stdout.splitlines() != [first_line, identity_line] or result.stderr:
            raise SystemExit(f"{label} CLI did not preserve the path line and report exact unsigned build identity")

    def require_cli_failure_without_identity(label: str, result: subprocess.CompletedProcess[str]) -> None:
        if result.returncode == 0 or "Unsigned consistency verified for build " in result.stdout:
            raise SystemExit(f"{label} CLI failure returned success or printed success identity")

    def require_artifact_membership_diagnostics() -> None:
        raw_name_one = "unexpected\n\x1braw-one.txt"
        raw_name_two = "extra\x07raw-two.txt"
        membership_prefix = "Artifact directory must contain only the four expected regular files"
        initial_original_artifacts = snapshot(artifacts_a)
        cases = (
            ("missing-only", (FILE_INVENTORY_NAME,), (),
             f"{membership_prefix} (missing expected names: [{FILE_INVENTORY_NAME}]; extra entry count: 0)"),
            ("extra-only", (), (raw_name_one,),
             f"{membership_prefix} (missing expected names: [none]; extra entry count: 1)"),
            ("combined", ("package-evidence.json", FILE_INVENTORY_NAME), (raw_name_one, raw_name_two),
             f"{membership_prefix} (missing expected names: [{FILE_INVENTORY_NAME}, package-evidence.json]; extra entry count: 2)"),
        )
        for label, missing_names, extra_names, expected_message in cases:
            candidate = fixture_root / f"artifact-membership-{label}"
            shutil.copytree(artifacts_a, candidate)
            for name in missing_names:
                (candidate / name).unlink()
            for name in extra_names:
                (candidate / name).write_bytes(b"inert unexpected entry")
            initial_candidate = snapshot(candidate)
            initial_stage = snapshot(stage_a)
            for command in ("stage-linux-package.py", "recheck-linux-package.py"):
                target = private_parent / f"diagnostic-{label}"
                result = run_cli(command, candidate, commit_a, target if command == "stage-linux-package.py" else stage_a)
                require_cli_failure_without_identity(f"{label} {command}", result)
                output = result.stdout + result.stderr
                if result.returncode != 2 or result.stdout or expected_message not in result.stderr:
                    raise SystemExit(f"{label} {command} did not print the exact expected artifact membership diagnostic")
                if any(name in output for name in extra_names):
                    raise SystemExit(f"{label} {command} exposed an unexpected artifact entry name")
                if (target.exists() or snapshot(candidate) != initial_candidate or snapshot(stage_a) != initial_stage
                        or snapshot(artifacts_a) != initial_original_artifacts):
                    raise SystemExit(f"{label} {command} changed its target, input artifacts, or existing stage")

        wrong_sha = fixture_root / "artifact-membership-wrong-sha"
        shutil.copytree(artifacts_a, wrong_sha)
        checksum_path = wrong_sha / "SHA256SUMS"
        checksum_path.write_text(f"{'0' * 64}  anything-bridge-linux-x64-{commit_a}.tar.gz\n", encoding="ascii")
        initial_wrong_sha = snapshot(wrong_sha)
        initial_stage = snapshot(stage_a)
        for command in ("stage-linux-package.py", "recheck-linux-package.py"):
            target = private_parent / "diagnostic-wrong-sha"
            result = run_cli(command, wrong_sha, commit_a, target if command == "stage-linux-package.py" else stage_a)
            require_cli_failure_without_identity(f"wrong SHA {command}", result)
            if (result.returncode != 2 or result.stdout
                    or "Linux package checksum verification failed" not in result.stderr):
                raise SystemExit(f"Wrong SHA {command} changed its existing checksum failure diagnostic")
            if (target.exists() or snapshot(wrong_sha) != initial_wrong_sha or snapshot(stage_a) != initial_stage
                    or snapshot(artifacts_a) != initial_original_artifacts):
                raise SystemExit(f"Wrong SHA {command} changed its target, input artifacts, or existing stage")

    stage_a_result = run_cli("stage-linux-package.py", artifacts_a, commit_a, stage_a)
    require_cli_success(
        "Build A stage",
        stage_a_result,
        f"Verified Linux x64 package staged at {stage_a}",
        commit_a,
    )
    stage_b_result = run_cli("stage-linux-package.py", artifacts_b, commit_b, stage_b)
    require_cli_success(
        "Build B stage",
        stage_b_result,
        f"Verified Linux x64 package staged at {stage_b}",
        commit_b,
    )
    if (stage_a / "AnythingBridge.Cli").read_bytes() != payload_a or (
        stage_b / "AnythingBridge.Cli"
    ).read_bytes() != payload_b:
        raise SystemExit("Side-by-side stages did not preserve their distinct inert payloads")
    if (snapshot(artifacts_a), snapshot(artifacts_b)) != (initial_artifacts_a, initial_artifacts_b):
        raise SystemExit("CLI staging modified original artifact inputs")

    mismatch_stage = private_parent / "stage-mismatch"
    mismatch_result = run_cli("stage-linux-package.py", artifacts_a, commit_b, mismatch_stage)
    require_cli_failure_without_identity("Mismatched build stage", mismatch_result)
    if mismatch_stage.exists():
        raise SystemExit("Mismatched build stage CLI left a final target")

    initial_stage_a = snapshot(stage_a)
    initial_stage_b = snapshot(stage_b)
    recheck_a_result = run_cli("recheck-linux-package.py", artifacts_a, commit_a, stage_a)
    require_cli_success(
        "Build A recheck",
        recheck_a_result,
        f"Linux x64 stage matches the reviewed artifact: {stage_a}",
        commit_a,
    )
    recheck_b_result = run_cli("recheck-linux-package.py", artifacts_b, commit_b, stage_b)
    require_cli_success(
        "Build B recheck",
        recheck_b_result,
        f"Linux x64 stage matches the reviewed artifact: {stage_b}",
        commit_b,
    )
    if (snapshot(artifacts_a), snapshot(artifacts_b), snapshot(stage_a), snapshot(stage_b)) != (
        initial_artifacts_a, initial_artifacts_b, initial_stage_a, initial_stage_b
    ):
        raise SystemExit("Positive side-by-side rechecks modified original inputs or stages")

    require_artifact_membership_diagnostics()

    require_recheck_failure("Wrong build pairing", artifacts_b, commit_b, stage_a)
    require_recheck_failure("Wrong commit identity", artifacts_a, commit_b, stage_a)
    require_cli_failure_without_identity(
        "Wrong build pairing recheck",
        run_cli("recheck-linux-package.py", artifacts_b, commit_b, stage_a),
    )
    require_cli_failure_without_identity(
        "Wrong commit identity recheck",
        run_cli("recheck-linux-package.py", artifacts_a, commit_b, stage_a),
    )
    if (snapshot(artifacts_a), snapshot(artifacts_b), snapshot(stage_a), snapshot(stage_b)) != (
        initial_artifacts_a, initial_artifacts_b, initial_stage_a, initial_stage_b
    ):
        raise SystemExit("Rejected pairing or identity checks modified original inputs or stages")

    later_executable = stage_b / "AnythingBridge.Cli"
    later_executable.write_bytes(b"C" * len(payload_b))
    tampered_stage_b = snapshot(stage_b)
    require_recheck_failure("Tampered later", artifacts_b, commit_b, stage_b)
    require_cli_failure_without_identity(
        "Tampered stage recheck",
        run_cli("recheck-linux-package.py", artifacts_b, commit_b, stage_b),
    )
    if (snapshot(stage_a), snapshot(stage_b), snapshot(artifacts_a), snapshot(artifacts_b)) != (
        initial_stage_a, tampered_stage_b, initial_artifacts_a, initial_artifacts_b
    ):
        raise SystemExit("Rejected later candidate changed a stage or original inputs")

    # Separate deliberate rollback decision after the failed newer-stage recheck.
    recheck_staged_package(artifacts_a, commit_a, stage_a)
    rollback_selection = stage_a
    if (rollback_selection / "AnythingBridge.Cli").read_bytes() != payload_a or (
        snapshot(stage_a), snapshot(stage_b), snapshot(artifacts_a), snapshot(artifacts_b)
    ) != (initial_stage_a, tampered_stage_b, initial_artifacts_a, initial_artifacts_b):
        raise SystemExit("Earlier-stage rollback selection changed a stage or original inputs")
    print("Offline distinct-build side-by-side staging, pairing, rollback selection, and preservation fixture passed")
    print("Offline Linux stage/recheck CLI identity and failure fixtures passed")


def run_linux_package_fixtures() -> None:
    with tempfile.TemporaryDirectory(prefix="anything-bridge-linux-fixture-") as temporary:
        root = Path(temporary)
        valid_archive = root / "valid.tar.gz"
        _archive(valid_archive, [
            ("AnythingBridge.Cli", b"inert executable bytes", "file", 0o755),
            ("runtimes/", None, "directory", 0o755),
            ("runtimes/linux-x64/", None, "directory", 0o755),
            ("runtimes/linux-x64/native.bin", b"native fixture", "file", 0o644),
        ])
        destination = root / "valid-out"
        destination.mkdir()
        extract_bounded(valid_archive, destination)
        if (destination / "AnythingBridge.Cli").read_bytes() != b"inert executable bytes":
            raise SystemExit("Valid bounded extraction fixture produced different bytes")
        # Reproduce the real producer archive layout and a group-writable source umask.
        producer = root / "producer"
        producer.mkdir(mode=0o775)
        producer.chmod(0o775)
        sample = producer / "AnythingBridge.Cli"
        sample.write_bytes(b"inert executable bytes")
        sample.chmod(0o775)
        runtime = producer / "runtime.dll"
        runtime.write_bytes(b"inert library bytes")
        runtime.chmod(0o764)
        producer_archive = Path(shutil.make_archive(str(root / "producer-actual"), "gztar", producer))
        producer_out = root / "producer-out"
        producer_out.mkdir()
        extract_bounded(producer_archive, producer_out)
        assert (producer_out / sample.name).read_bytes() == sample.read_bytes()
        assert stat.S_IMODE((producer_out / sample.name).stat().st_mode) == 0o755
        assert stat.S_IMODE((producer_out / runtime.name).stat().st_mode) == 0o755
        print("Offline valid bounded tar extraction and exact producer layout fixtures passed")

        _reject(root, "traversal", [("../escape", b"bad", "file", 0o644)])
        _reject(root, "absolute", [("/absolute", b"bad", "file", 0o644)])
        for label, kind in (("symlink", "symlink"), ("hardlink", "hardlink"), ("fifo", "fifo")):
            _reject(root, label, [("link", None, kind, 0o644)])
        _reject(root, "duplicate", [
            ("same", b"one", "file", 0o644), ("same", b"two", "file", 0o644),
        ])
        _reject(root, "alias-collision", [("same", b"one", "file", 0o644), ("./same", b"two", "file", 0o644)])
        _reject(root, "prefix-traversal", [("./../escape", b"bad", "file", 0o644)])
        _reject(root, "implicit-case-collision", [("Dir/a", b"one", "file", 0o644), ("dir/b", b"two", "file", 0o644)])
        _reject(root, "case-collision", [
            ("Name", b"one", "file", 0o644), ("name", b"two", "file", 0o644),
        ])
        _reject(root, "file-directory-collision", [
            ("parent", b"one", "file", 0o644), ("parent/child", b"two", "file", 0o644),
        ])
        _reject(root, "permissions", [("bad-mode", b"bad", "file", 0o666)])
        print("Offline unsafe path, link, type, collision, and permission fixtures passed")

        corrupt = root / "corrupt.tar.gz"
        corrupt.write_bytes(b"not a gzip archive")
        corrupt_out = root / "corrupt-out"
        corrupt_out.mkdir()
        try:
            extract_bounded(corrupt, corrupt_out)
        except ValueError:
            pass
        else:
            raise SystemExit("Corrupt gzip fixture was accepted")
        print("Offline corrupt tar.gz fixture passed")

        package = root / "package"
        artifacts = root / "artifacts"
        package.mkdir()
        artifacts.mkdir()
        runtime_target = ".NETCoreApp,Version=v10.0/linux-x64"
        manifest = {
            "runtimeTarget": {"name": runtime_target},
            "targets": {runtime_target: {"Fixture/1.0.0": {"runtime": {}}}},
            "libraries": {"Fixture/1.0.0": {"type": "package"}},
        }
        (package / "AnythingBridge.Cli.deps.json").write_text(json.dumps(manifest), encoding="utf-8")
        write_embedded_evidence(package, COMMIT, "linux-x64")
        (package / "AnythingBridge.Cli.runtimeconfig.json").write_text(
            json.dumps({"runtimeOptions": {"tfm": "net10.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "10.0.0"}]}}),
            encoding="utf-8",
        )
        (package / "AnythingBridge.Cli").write_bytes(b"inert executable bytes")
        (package / "AnythingBridge.Cli").chmod(0o755)
        embedded = verify_embedded_evidence(package, COMMIT, "linux-x64")
        archive = artifacts / f"anything-bridge-linux-x64-{COMMIT}.tar.gz"
        _archive(archive, [(path.name, path.read_bytes(), "file", 0o644) for path in sorted(package.iterdir())])
        evidence_path = write_artifact_evidence(artifacts, archive, package, COMMIT, "linux-x64")
        write_file_inventory(package, artifacts / FILE_INVENTORY_NAME)
        evidence = verify_artifact_evidence(evidence_path, archive, COMMIT, "linux-x64")
        verify_artifact_binding(evidence, embedded)
        sums = artifacts / "SHA256SUMS"
        sums.write_text(f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n", encoding="ascii")
        verify_checksum(artifacts, archive)
        sums.write_text(f"{'0' * 64}  {archive.name}\n", encoding="ascii")
        try:
            verify_checksum(artifacts, archive)
        except ValueError:
            pass
        else:
            raise SystemExit("Wrong package digest fixture was accepted")
        sums.write_text(f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n", encoding="ascii")
        try:
            verify_checksum(artifacts, archive.with_name("wrong.tar.gz"))
        except ValueError:
            pass
        else:
            raise SystemExit("Wrong SHA256SUMS filename fixture was accepted")
        for wrong_commit, wrong_rid in (("b" * 40, "linux-x64"), (COMMIT, "win-x64")):
            try:
                verify_artifact_evidence(evidence_path, archive, wrong_commit, wrong_rid)
            except ValueError:
                pass
            else:
                raise SystemExit("Wrong commit/RID package evidence fixture was accepted")
        wrong_metadata = root / "wrong-metadata"
        wrong_metadata.mkdir()
        for path in package.iterdir():
            (wrong_metadata / path.name).write_bytes(path.read_bytes())
        metadata_path = wrong_metadata / "anything-bridge.build-metadata.json"
        metadata = json.loads(metadata_path.read_text(encoding="utf-8"))
        metadata["commit"] = "b" * 40
        metadata_path.write_text(json.dumps(metadata), encoding="utf-8")
        try:
            verify_embedded_evidence(wrong_metadata, COMMIT, "linux-x64")
        except ValueError:
            pass
        else:
            raise SystemExit("Wrong embedded metadata fixture was accepted")
        print("Offline checksum, expected commit/RID, artifact binding, and embedded metadata fixtures passed")

        private = root / "private"
        private.mkdir(mode=0o700)
        private.chmod(0o700)
        staged = stage_package(artifacts, COMMIT, private / "first")
        if (staged / "AnythingBridge.Cli").read_bytes() != b"inert executable bytes":
            raise SystemExit("Local staging changed inert package bytes")
        artifact_before_recheck = {path.name: hashlib.sha256(path.read_bytes()).digest() for path in artifacts.iterdir()}
        stage_before_recheck = {path.relative_to(staged).as_posix(): hashlib.sha256(path.read_bytes()).digest()
                                for path in staged.rglob("*") if path.is_file()}
        recheck_staged_package(artifacts, COMMIT, staged)
        if artifact_before_recheck != {path.name: hashlib.sha256(path.read_bytes()).digest() for path in artifacts.iterdir()}:
            raise SystemExit("Positive package recheck modified original artifact inputs")
        if stage_before_recheck != {path.relative_to(staged).as_posix(): hashlib.sha256(path.read_bytes()).digest()
                                    for path in staged.rglob("*") if path.is_file()}:
            raise SystemExit("Positive package recheck modified the stage")
        executable = staged / "AnythingBridge.Cli"
        original_executable = executable.read_bytes()
        original_mode = executable.stat().st_mode & 0o777
        executable.write_bytes(bytes([original_executable[0] ^ 1]) + original_executable[1:])
        try:
            recheck_staged_package(artifacts, COMMIT, staged)
        except ValueError:
            pass
        else:
            raise SystemExit("Same-length changed stage file passed package recheck")
        # An altered inventory is not authority: even matching staged bytes must
        # still match the unchanged archive and its existing package evidence.
        inventory_path = artifacts / FILE_INVENTORY_NAME
        original_inventory = inventory_path.read_bytes()
        executable.write_bytes(bytes([original_executable[0] ^ 1]) + original_executable[1:])
        try:
            write_file_inventory(staged, inventory_path)
            try:
                recheck_staged_package(artifacts, COMMIT, staged)
            except ValueError:
                pass
            else:
                raise SystemExit("Changed stage and matching substituted inventory passed recheck against unchanged archive")
        finally:
            executable.write_bytes(original_executable)
            inventory_path.write_bytes(original_inventory)
        (staged / "extra-fixture-file").write_bytes(b"extra")
        try:
            recheck_staged_package(artifacts, COMMIT, staged)
        except ValueError:
            pass
        else:
            raise SystemExit("Extra staged file passed package recheck")
        (staged / "extra-fixture-file").unlink()
        executable.unlink()
        try:
            recheck_staged_package(artifacts, COMMIT, staged)
        except ValueError:
            pass
        else:
            raise SystemExit("Missing staged file passed package recheck")
        executable.write_bytes(original_executable)
        executable.chmod(original_mode)
        recheck_staged_package(artifacts, COMMIT, staged)
        executable.chmod(original_mode ^ 0o100)
        try:
            recheck_staged_package(artifacts, COMMIT, staged)
        except ValueError:
            pass
        else:
            raise SystemExit("Changed executable mode passed recheck")
        executable.chmod(original_mode)
        unexpected_directory = staged / "unexpected-empty-directory"
        unexpected_directory.mkdir()
        try:
            recheck_staged_package(artifacts, COMMIT, staged)
        except ValueError:
            pass
        else:
            raise SystemExit("Unexpected empty stage directory passed recheck")
        unexpected_directory.rmdir()
        recheck_staged_package(artifacts, COMMIT, staged)
        for label in ("symlink", "fifo"):
            special = staged / f"{label}-fixture"
            if label == "symlink":
                special.symlink_to(executable.name)
            else:
                os.mkfifo(special)
            try:
                recheck_staged_package(artifacts, COMMIT, staged)
            except (OSError, ValueError):
                pass
            else:
                raise SystemExit(f"{label} in stage passed package recheck")
            special.unlink()
            recheck_staged_package(artifacts, COMMIT, staged)
        if artifact_before_recheck != {path.name: hashlib.sha256(path.read_bytes()).digest() for path in artifacts.iterdir()}:
            raise SystemExit("Negative package rechecks modified original artifact inputs")
        print("Offline passive private-stage recheck positive, tampering, special-file, and preservation fixtures passed")
        # Causal test: changing the original archive after snapshot validation
        # must not change the bytes extracted or published from the private copy.
        mutable = root / "mutable-artifacts"
        shutil.copytree(artifacts, mutable)
        original_archive = mutable / archive.name
        original_bytes = original_archive.read_bytes()
        def mutate_before_extract(snapshot_archive, target):
            original_archive.write_bytes(b"changed after validation")
            if snapshot_archive.read_bytes() != original_bytes:
                raise SystemExit("Private snapshot did not retain the validated archive")
            return extract_bounded(snapshot_archive, target)
        with patch("linux_package_staging.extract_bounded", side_effect=mutate_before_extract):
            isolated = stage_package(mutable, COMMIT, private / "snapshot-control")
        if original_archive.read_bytes() == original_bytes or (isolated / "AnythingBridge.Cli").read_bytes() != b"inert executable bytes":
            raise SystemExit("Snapshot isolation control failed")
        for label in ("symlink", "fifo"):
            invalid = root / f"{label}-artifact"
            shutil.copytree(artifacts, invalid)
            member = invalid / "SHA256SUMS"
            member.unlink()
            if label == "symlink":
                member.symlink_to(artifacts / "SHA256SUMS")
            else:
                os.mkfifo(member)
            final = private / f"{label}-input"
            try:
                stage_package(invalid, COMMIT, final)
            except (ValueError, OSError):
                pass
            else:
                raise SystemExit("Nonregular artifact was staged")
            if final.exists():
                raise SystemExit("Nonregular artifact produced a final stage")
        if any(path.name.startswith((".anything-bridge-stage-", ".anything-bridge-input-")) for path in private.iterdir()):
            raise SystemExit("Snapshot control left temporary directories")
        print("Offline private snapshot mutation and nonregular file controls passed")
        try:
            stage_package(artifacts, COMMIT, staged)
        except FileExistsError:
            pass
        else:
            raise SystemExit("Existing stage target was accepted for replacement")
        (private / "existing").mkdir()
        marker = private / "existing" / "keep.txt"
        marker.write_text("preserve", encoding="ascii")
        try:
            stage_package(artifacts, COMMIT, private / "existing")
        except FileExistsError:
            pass
        else:
            raise SystemExit("Pre-existing target directory was accepted")
        if marker.read_text(encoding="ascii") != "preserve":
            raise SystemExit("Pre-existing target content was altered")

        target_link = private / "target-link"
        target_link.symlink_to(staged, target_is_directory=True)
        try:
            stage_package(artifacts, COMMIT, target_link)
        except FileExistsError:
            pass
        else:
            raise SystemExit("Symbolic-link target was accepted")
        wrong_mode = root / "not-private"
        wrong_mode.mkdir(mode=0o755)
        wrong_mode.chmod(0o755)
        if stat.S_IMODE(wrong_mode.stat().st_mode) != 0o755:
            raise SystemExit("Non-private target parent fixture requires mode 0755")
        try:
            stage_package(artifacts, COMMIT, wrong_mode / "target")
        except ValueError:
            pass
        else:
            raise SystemExit("Non-private target parent was accepted")

        extra_artifacts = root / "extra-artifacts"
        shutil.copytree(artifacts, extra_artifacts)
        (extra_artifacts / "unexpected.txt").write_text("extra", encoding="ascii")
        try:
            stage_package(extra_artifacts, COMMIT, private / "extra-rejected")
        except ValueError:
            pass
        else:
            raise SystemExit("Unexpected artifact-directory member was accepted")
        artifact_alias = root / "artifact-alias"
        artifact_alias.symlink_to(artifacts, target_is_directory=True)
        try:
            stage_package(artifact_alias, COMMIT, private / "artifact-alias-rejected")
        except ValueError:
            pass
        else:
            raise SystemExit("Symbolic-link artifact-directory alias was accepted")

        bad_artifacts = root / "bad-artifacts"
        shutil.copytree(artifacts, bad_artifacts)
        (bad_artifacts / "SHA256SUMS").write_text(f"{'0' * 64}  {archive.name}\n", encoding="ascii")
        try:
            stage_package(bad_artifacts, COMMIT, private / "failed")
        except ValueError:
            pass
        else:
            raise SystemExit("Checksum failure was staged")
        if (private / "failed").exists() or any(path.name.startswith((".anything-bridge-stage-", ".anything-bridge-input-")) for path in private.iterdir()):
            raise SystemExit("Failed verification left a stage or partial final target")

        bad_archive_directory = root / "bad-archive-artifacts"
        shutil.copytree(artifacts, bad_archive_directory)
        bad_archive = bad_archive_directory / archive.name
        _archive(bad_archive, [("../escape", b"inert", "file", 0o644)])
        (bad_archive_directory / "SHA256SUMS").write_text(
            f"{hashlib.sha256(bad_archive.read_bytes()).hexdigest()}  {bad_archive.name}\n", encoding="ascii"
        )
        write_artifact_evidence(bad_archive_directory, bad_archive, package, COMMIT, "linux-x64")
        try:
            stage_package(bad_archive_directory, COMMIT, private / "bad-archive")
        except ValueError:
            pass
        else:
            raise SystemExit("Unsafe archive was staged")
        if (private / "bad-archive").exists() or any(
            path.name.startswith((".anything-bridge-stage-", ".anything-bridge-input-")) for path in private.iterdir()
        ):
            raise SystemExit("Archive verification failure left a temporary or final stage")

        aliased_parent = root / "private-alias"
        aliased_parent.symlink_to(private, target_is_directory=True)
        try:
            stage_package(artifacts, COMMIT, aliased_parent / "alias-target")
        except ValueError:
            pass
        else:
            raise SystemExit("Symlink parent alias was accepted")
        print("Offline local staging, no-replacement, cleanup, and path safety fixtures passed")
        run_two_build_side_by_side_fixture(root)


if __name__ == "__main__":
    run_linux_package_fixtures()
