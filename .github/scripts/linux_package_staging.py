"""Verify and atomically stage an inert Linux x64 package without running it."""

from __future__ import annotations

import ctypes
import errno
import os
from pathlib import Path
import re
import shutil
import stat
import tempfile

from linux_package_archive import MAX_UNCOMPRESSED_BYTES, extract_bounded
from package_checksum import verify_checksum
from package_evidence import verify_artifact_binding, verify_artifact_evidence, verify_embedded_evidence
from package_file_inventory import FILE_INVENTORY_NAME, verify_file_inventory, verify_private_stage_inventory
from package_runtime_config import verify_runtime_config

_ARTIFACT_EVIDENCE = "package-evidence.json"
_MAX_SIDECAR_BYTES = 4 * 1024 * 1024


def _private_parent(target: Path) -> Path:
    if os.name != "posix" or not hasattr(os, "geteuid") or not hasattr(os, "uname") or os.uname().sysname != "Linux":
        raise ValueError("Local package staging is supported only on Linux")
    if not target.is_absolute() or ".." in target.parts or target.name in {"", ".", ".."}:
        raise ValueError("Target must be an absolute fresh path directly below an existing private directory")
    parent = target.parent
    if parent.resolve(strict=True) != parent:
        raise ValueError("Target parent must not contain a symbolic link or path alias")
    info = parent.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.geteuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise ValueError("Target parent must be an owner-owned mode 0700 directory")
    if target.exists() or target.is_symlink():
        raise FileExistsError(f"Target already exists: {target}")
    return parent


def _artifact_names(build_sha: str) -> set[str]:
    if re.fullmatch(r"[0-9a-f]{40}", build_sha) is None:
        raise ValueError("Build SHA must be exactly 40 lowercase hexadecimal characters")
    return {f"anything-bridge-linux-x64-{build_sha}.tar.gz", _ARTIFACT_EVIDENCE,
            "SHA256SUMS", FILE_INVENTORY_NAME}


def _snapshot_artifacts(artifact_directory: Path, build_sha: str, snapshot: Path) -> None:
    """Copy the four bounded regular inputs from fixed handles into private storage."""
    expected = _artifact_names(build_sha)
    supplied = artifact_directory if artifact_directory.is_absolute() else Path.cwd() / artifact_directory
    if ".." in supplied.parts or supplied.resolve(strict=True) != supplied:
        raise ValueError("Artifact directory path must not contain a symbolic link or path alias")
    directory = os.open(supplied, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        actual = set(os.listdir(directory))
        if actual != expected:
            missing = ", ".join(sorted(expected - actual)) or "none"
            extra_count = len(actual - expected)
            raise ValueError(
                "Artifact directory must contain only the four expected regular files "
                f"(missing expected names: [{missing}]; extra entry count: {extra_count})"
            )
        for name in sorted(expected):
            limit = MAX_UNCOMPRESSED_BYTES if name.endswith(".tar.gz") else _MAX_SIDECAR_BYTES
            descriptor = os.open(name, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW, dir_fd=directory)
            with os.fdopen(descriptor, "rb") as stream:
                before = os.fstat(stream.fileno())
                if not stat.S_ISREG(before.st_mode) or not 0 < before.st_size <= limit:
                    raise ValueError("Artifact input is not a bounded regular file")
                with (snapshot / name).open("xb") as output:
                    remaining = before.st_size
                    while remaining:
                        chunk = stream.read(min(1024 * 1024, remaining))
                        if not chunk:
                            raise ValueError("Artifact input changed during snapshot")
                        output.write(chunk)
                        remaining -= len(chunk)
                    if stream.read(1):
                        raise ValueError("Artifact input changed during snapshot")
                after = os.fstat(stream.fileno())
                if (before.st_size, before.st_mtime_ns, before.st_ctime_ns) != (
                    after.st_size, after.st_mtime_ns, after.st_ctime_ns
                ):
                    raise ValueError("Artifact input changed during snapshot")
        if set(os.listdir(directory)) != expected:
            raise ValueError("Artifact directory changed during snapshot")
    finally:
        os.close(directory)


def _validate_artifacts(snapshot: Path, build_sha: str) -> tuple[Path, dict]:
    archive = snapshot / f"anything-bridge-linux-x64-{build_sha}.tar.gz"
    verify_checksum(snapshot, archive)
    evidence = verify_artifact_evidence(snapshot / _ARTIFACT_EVIDENCE, archive, build_sha, "linux-x64")
    return archive, evidence


def _publish_noreplace(source: Path, parent: Path, target_name: str) -> None:
    try:
        renameat2 = ctypes.CDLL(None, use_errno=True).renameat2
    except AttributeError as error:
        raise RuntimeError("Linux renameat2(RENAME_NOREPLACE) is unavailable; refusing unsafe publication") from error
    renameat2.argtypes = (ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint)
    renameat2.restype = ctypes.c_int
    result = renameat2(-100, os.fsencode(source), -100, os.fsencode(parent / target_name), 1)
    if result != 0:
        code = ctypes.get_errno()
        if code in {errno.ENOSYS, errno.EINVAL, errno.EOPNOTSUPP}:
            raise RuntimeError("Kernel does not support safe no-replacement publication")
        raise OSError(code, os.strerror(code), str(parent / target_name))


def stage_package(artifact_directory: Path, build_sha: str, target: Path) -> Path:
    """Verify all package evidence in a private stage, then publish it without replacement."""
    target = Path(target)
    parent = _private_parent(target)
    with tempfile.TemporaryDirectory(prefix=".anything-bridge-input-", dir=parent) as temporary:
        snapshot = Path(temporary)
        _snapshot_artifacts(Path(artifact_directory), build_sha, snapshot)
        archive, evidence = _validate_artifacts(snapshot, build_sha)
        stage = Path(tempfile.mkdtemp(prefix=".anything-bridge-stage-", dir=parent))
        try:
            extract_bounded(archive, stage)
            embedded = verify_embedded_evidence(stage, build_sha, "linux-x64")
            verify_artifact_binding(evidence, embedded)
            verify_runtime_config(stage)
            verify_file_inventory(snapshot / FILE_INVENTORY_NAME, stage)
            _publish_noreplace(stage, parent, target.name)
        except BaseException:
            # Only the private stage created here is cleaned, never the requested target.
            if stage.exists():
                shutil.rmtree(stage)
            raise
    return target


def recheck_staged_package(artifact_directory: Path, build_sha: str, stage: Path) -> None:
    """Passively compare an existing private stage with its original four inputs."""
    if (os.name != "posix" or not hasattr(os, "uname") or os.uname().sysname != "Linux"
            or os.uname().machine not in {"x86_64", "amd64"}):
        raise ValueError("Local package recheck is supported only on Linux x64")
    with tempfile.TemporaryDirectory(prefix=".anything-bridge-recheck-") as temporary:
        snapshot = Path(temporary)
        _snapshot_artifacts(Path(artifact_directory), build_sha, snapshot)
        archive, evidence = _validate_artifacts(snapshot, build_sha)
        # The unsigned external inventory does not independently bind the tarball.
        # Verify it against a private bounded extraction before trusting its paths.
        extracted = snapshot / "verified-package"
        extracted.mkdir(mode=0o700)
        extract_bounded(archive, extracted)
        embedded = verify_embedded_evidence(extracted, build_sha, "linux-x64")
        verify_artifact_binding(evidence, embedded)
        verify_runtime_config(extracted)
        inventory = snapshot / FILE_INVENTORY_NAME
        verify_file_inventory(inventory, extracted)
        verify_private_stage_inventory(inventory, Path(stage), extracted)
