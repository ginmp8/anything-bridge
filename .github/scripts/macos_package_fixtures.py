"""Inert fixtures for macOS runtime and native architecture binding."""

from __future__ import annotations

import json
from pathlib import Path
import shutil
import tempfile

from macos_package_arch import runtime_identifier
from package_evidence import write_embedded_evidence, write_artifact_evidence, verify_artifact_evidence, verify_artifact_binding, verify_embedded_evidence
from package_runtime_config import verify_runtime_config


def run_macos_package_fixtures() -> None:
    if runtime_identifier("ARM64", "arm64", "Darwin") != "osx-arm64":
        raise SystemExit("Native ARM64 macOS mapping fixture failed")
    if runtime_identifier("X64", "x86_64", "Darwin") != "osx-x64":
        raise SystemExit("Native X64 macOS mapping fixture failed")
    for runner_arch, machine, system in (("ARM64", "x86_64", "Darwin"), ("X64", "arm64", "Darwin"), ("MIPS", "mips", "Darwin"), ("X64", "x86_64", "Linux")):
        try:
            runtime_identifier(runner_arch, machine, system)
        except ValueError:
            continue
        raise SystemExit("Mismatched or unsupported macOS architecture fixture was accepted")
    print("Offline macOS RID and native architecture fixtures passed")

    with tempfile.TemporaryDirectory(prefix="macos-package-evidence-") as temp:
        root = Path(temp)
        commit = "a" * 40
        for rid, wrong in (("osx-arm64", "osx-x64"), ("osx-x64", "osx-arm64")):
            package = root / rid
            package.mkdir()
            runtime_target = ".NETCoreApp,Version=v10.0/" + rid
            manifest = {"runtimeTarget": {"name": runtime_target}, "targets": {runtime_target: {"Fixture/1.0.0": {"runtime": {}}}}, "libraries": {"Fixture/1.0.0": {"type": "package"}}}
            (package / "AnythingBridge.Cli.deps.json").write_text(json.dumps(manifest), encoding="utf-8")
            runtime = package / "AnythingBridge.Cli.runtimeconfig.json"
            config = {"runtimeOptions": {"tfm": "net10.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "10.0.0"}]}}
            runtime.write_text(json.dumps(config), encoding="utf-8")
            verify_runtime_config(package)
            embedded = write_embedded_evidence(package, commit, rid)
            archive = Path(shutil.make_archive(str(root / f"anything-bridge-{rid}-{commit}"), "gztar", package))
            evidence_path = write_artifact_evidence(root, archive, package, commit, rid)
            verify_artifact_binding(verify_artifact_evidence(evidence_path, archive, commit, rid), embedded)
            for check in (lambda: verify_artifact_evidence(evidence_path, archive, commit, wrong), lambda: verify_embedded_evidence(package, commit, wrong)):
                try:
                    check()
                except ValueError:
                    pass
                else:
                    raise AssertionError("Foreign macOS RID evidence accepted")
            config["runtimeOptions"]["tfm"] = "net9.0"
            runtime.write_text(json.dumps(config), encoding="utf-8")
            try:
                verify_runtime_config(package)
            except ValueError:
                pass
            else:
                raise AssertionError("Incorrect runtime target accepted")
    print("Offline macOS evidence and runtime-config fixtures passed")


if __name__ == "__main__":
    run_macos_package_fixtures()
