"""Deterministic inert fixtures for Linux package validation boundaries."""

from __future__ import annotations

import hashlib
import io
import json
from pathlib import Path
import tarfile
import shutil
import stat
import tempfile

from linux_package_archive import extract_bounded
from package_evidence import (
    verify_artifact_binding,
    verify_artifact_evidence,
    verify_embedded_evidence,
    write_artifact_evidence,
    write_embedded_evidence,
)
from package_checksum import verify_checksum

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
        embedded = verify_embedded_evidence(package, COMMIT, "linux-x64")
        archive = artifacts / f"anything-bridge-linux-x64-{COMMIT}.tar.gz"
        _archive(archive, [(path.name, path.read_bytes(), "file", 0o644) for path in sorted(package.iterdir())])
        evidence_path = write_artifact_evidence(artifacts, archive, package, COMMIT, "linux-x64")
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


if __name__ == "__main__":
    run_linux_package_fixtures()
