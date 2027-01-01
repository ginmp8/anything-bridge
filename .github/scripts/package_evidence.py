"""Create and verify the package's offline dependency and build evidence."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import re
from urllib.parse import quote

DEPENDENCY_MANIFEST_NAME = "AnythingBridge.Cli.deps.json"
DEPENDENCY_INVENTORY_NAME = "anything-bridge.dependency-inventory.json"
SBOM_NAME = "anything-bridge.sbom.cdx.json"
BUILD_METADATA_NAME = "anything-bridge.build-metadata.json"
ARTIFACT_EVIDENCE_NAME = "package-evidence.json"

_RUNTIME_IDENTIFIERS = {"win-x64", "linux-x64", "osx-arm64", "osx-x64"}


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def _read_json(path: Path) -> dict:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError(f"Cannot read {path.name} as UTF-8 JSON") from error
    if not isinstance(value, dict):
        raise ValueError(f"Expected a JSON object in {path.name}")
    return value


def _write_json(path: Path, value: dict) -> None:
    path.write_text(
        json.dumps(value, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
    )


def dependency_inventory(dependency_manifest: Path) -> dict:
    """Describe package libraries selected by the published .deps.json target."""
    manifest = _read_json(dependency_manifest)
    runtime_target = manifest.get("runtimeTarget", {}).get("name")
    targets = manifest.get("targets")
    libraries = manifest.get("libraries")
    if not isinstance(runtime_target, str) or not runtime_target:
        raise ValueError("Dependency manifest has no selected runtime target")
    if not isinstance(targets, dict) or not isinstance(targets.get(runtime_target), dict):
        raise ValueError("Dependency manifest is missing its selected runtime target")
    if not isinstance(libraries, dict):
        raise ValueError("Dependency manifest has no library inventory")

    packages = []
    for library_name in targets[runtime_target]:
        library = libraries.get(library_name)
        if not isinstance(library, dict):
            raise ValueError(f"Dependency target references an unknown library: {library_name}")
        if library.get("type") != "package":
            continue
        package_id, separator, version = library_name.rpartition("/")
        if not separator or not package_id or not version:
            raise ValueError(f"Package library has no id/version pair: {library_name}")
        packages.append({"id": package_id, "version": version})
    packages.sort(key=lambda package: (package["id"].casefold(), package["version"]))

    return {
        "format": "anything-bridge.dependency-inventory",
        "schemaVersion": 1,
        "sourceFile": DEPENDENCY_MANIFEST_NAME,
        "sourceSha256": sha256_file(dependency_manifest),
        "runtimeTarget": runtime_target,
        "packages": packages,
    }


def dependency_sbom(package_directory: Path, commit: str, runtime_identifier: str) -> dict:
    """Return the deterministic CycloneDX 1.6 package-library subset for this publish."""
    _validate_build_inputs(commit, runtime_identifier)
    inventory = dependency_inventory(package_directory / DEPENDENCY_MANIFEST_NAME)
    components = [
        {
            "type": "library",
            "name": package["id"],
            "version": package["version"],
            "purl": f"pkg:nuget/{quote(package['id'], safe='')}@{quote(package['version'], safe='')}",
        }
        for package in inventory["packages"]
    ]
    return {
        "bomFormat": "CycloneDX",
        "specVersion": "1.6",
        "version": 1,
        "metadata": {
            "component": {"type": "application", "name": "AnythingBridge.Cli"},
            "properties": [
                {"name": "anything-bridge:build-commit", "value": commit},
                {"name": "anything-bridge:runtime-identifier", "value": runtime_identifier},
                {"name": "anything-bridge:runtime-target", "value": inventory["runtimeTarget"]},
            ],
        },
        "components": components,
    }


def _validate_build_inputs(commit: str, runtime_identifier: str) -> None:
    if re.fullmatch(r"[0-9a-f]{40}", commit) is None:
        raise ValueError("Build commit must be a 40-character lowercase Git SHA")
    if runtime_identifier not in _RUNTIME_IDENTIFIERS:
        raise ValueError(f"Unsupported SDK runtime identifier: {runtime_identifier}")


def write_embedded_evidence(package_directory: Path, commit: str, runtime_identifier: str) -> dict:
    _validate_build_inputs(commit, runtime_identifier)
    dependency_manifest = package_directory / DEPENDENCY_MANIFEST_NAME
    inventory = dependency_inventory(dependency_manifest)
    inventory_path = package_directory / DEPENDENCY_INVENTORY_NAME
    _write_json(inventory_path, inventory)

    sbom_path = package_directory / SBOM_NAME
    _write_json(sbom_path, dependency_sbom(package_directory, commit, runtime_identifier))

    metadata_path = package_directory / BUILD_METADATA_NAME
    _write_json(metadata_path, {
        "format": "anything-bridge.build-metadata",
        "schemaVersion": 2,
        "signed": False,
        "commit": commit,
        "runtimeIdentifier": runtime_identifier,
        "dependencyManifest": {
            "file": DEPENDENCY_MANIFEST_NAME,
            "sha256": sha256_file(dependency_manifest),
        },
        "dependencyInventory": {
            "file": DEPENDENCY_INVENTORY_NAME,
            "sha256": sha256_file(inventory_path),
        },
        "sbom": {"file": SBOM_NAME, "sha256": sha256_file(sbom_path)},
    })
    return verify_embedded_evidence(package_directory, commit, runtime_identifier)


def verify_embedded_evidence(package_directory: Path, commit: str, runtime_identifier: str) -> dict:
    _validate_build_inputs(commit, runtime_identifier)
    dependency_manifest = package_directory / DEPENDENCY_MANIFEST_NAME
    inventory_path = package_directory / DEPENDENCY_INVENTORY_NAME
    sbom_path = package_directory / SBOM_NAME
    metadata_path = package_directory / BUILD_METADATA_NAME
    metadata = _read_json(metadata_path)
    inventory = _read_json(inventory_path)

    if metadata.get("format") != "anything-bridge.build-metadata" or metadata.get("schemaVersion") != 2:
        raise ValueError("Unsupported embedded build metadata format")
    if metadata.get("signed") is not False:
        raise ValueError("Build metadata must state that it is unsigned")
    if metadata.get("commit") != commit or metadata.get("runtimeIdentifier") != runtime_identifier:
        raise ValueError("Embedded build metadata does not match the expected commit and runtime")

    dependency_manifest_sha256 = sha256_file(dependency_manifest)
    dependency_inventory_sha256 = sha256_file(inventory_path)
    expected_inventory = dependency_inventory(dependency_manifest)
    expected_sbom = dependency_sbom(package_directory, commit, runtime_identifier)
    if expected_inventory["runtimeTarget"].rsplit("/", 1)[-1] != runtime_identifier:
        raise ValueError("Extracted dependency manifest does not match the expected runtime")
    if inventory != expected_inventory:
        raise ValueError("Embedded dependency inventory does not match the extracted dependency manifest")
    if _read_json(sbom_path) != expected_sbom:
        raise ValueError("Embedded CycloneDX SBOM does not match the extracted dependency manifest and build")
    if metadata.get("dependencyManifest") != {
        "file": DEPENDENCY_MANIFEST_NAME,
        "sha256": dependency_manifest_sha256,
    }:
        raise ValueError("Embedded build metadata does not match the extracted dependency manifest")
    if metadata.get("dependencyInventory") != {
        "file": DEPENDENCY_INVENTORY_NAME,
        "sha256": dependency_inventory_sha256,
    }:
        raise ValueError("Embedded build metadata does not match the extracted dependency inventory")
    if metadata.get("sbom") != {"file": SBOM_NAME, "sha256": sha256_file(sbom_path)}:
        raise ValueError("Embedded build metadata does not match the extracted CycloneDX SBOM")

    return {
        "metadataSha256": sha256_file(metadata_path),
        "dependencyInventorySha256": dependency_inventory_sha256,
        "dependencyManifestSha256": dependency_manifest_sha256,
        "sbomSha256": sha256_file(sbom_path),
    }


def write_artifact_evidence(
    artifact_directory: Path,
    archive: Path,
    package_directory: Path,
    commit: str,
    runtime_identifier: str,
) -> Path:
    embedded = verify_embedded_evidence(package_directory, commit, runtime_identifier)
    evidence_path = artifact_directory / ARTIFACT_EVIDENCE_NAME
    _write_json(evidence_path, {
        "format": "anything-bridge.package-evidence",
        "schemaVersion": 2,
        "signed": False,
        "archive": {"file": archive.name, "sha256": sha256_file(archive)},
        "commit": commit,
        "runtimeIdentifier": runtime_identifier,
        "embeddedBuildMetadata": {
            "file": BUILD_METADATA_NAME,
            "sha256": embedded["metadataSha256"],
        },
        "dependencyInventory": {
            "file": DEPENDENCY_INVENTORY_NAME,
            "sha256": embedded["dependencyInventorySha256"],
        },
        "sbom": {"file": SBOM_NAME, "sha256": embedded["sbomSha256"]},
    })
    return evidence_path


def verify_artifact_evidence(
    evidence_path: Path,
    archive: Path,
    expected_commit: str,
    expected_runtime_identifier: str,
) -> dict:
    _validate_build_inputs(expected_commit, expected_runtime_identifier)
    evidence = _read_json(evidence_path)
    if evidence.get("format") != "anything-bridge.package-evidence" or evidence.get("schemaVersion") != 2:
        raise ValueError("Unsupported package evidence format")
    if evidence.get("signed") is not False:
        raise ValueError("Package evidence must state that it is unsigned")
    if evidence.get("commit") != expected_commit or evidence.get("runtimeIdentifier") != expected_runtime_identifier:
        raise ValueError("Package evidence does not match the expected commit and runtime")
    if evidence.get("archive") != {"file": archive.name, "sha256": sha256_file(archive)}:
        raise ValueError("Package evidence does not match the downloaded archive")
    if evidence.get("embeddedBuildMetadata", {}).get("file") != BUILD_METADATA_NAME:
        raise ValueError("Package evidence names an unexpected embedded build metadata file")
    if evidence.get("dependencyInventory", {}).get("file") != DEPENDENCY_INVENTORY_NAME:
        raise ValueError("Package evidence names an unexpected dependency inventory file")
    sbom = evidence.get("sbom")
    if (not isinstance(sbom, dict) or sbom.get("file") != SBOM_NAME
            or not isinstance(sbom.get("sha256"), str)
            or re.fullmatch(r"[0-9a-f]{64}", sbom["sha256"]) is None):
        raise ValueError("Package evidence does not bind the CycloneDX SBOM")
    return evidence


def verify_artifact_binding(evidence: dict, embedded: dict) -> None:
    if evidence["embeddedBuildMetadata"].get("sha256") != embedded["metadataSha256"]:
        raise ValueError("Package evidence does not match the extracted build metadata")
    if evidence["dependencyInventory"].get("sha256") != embedded["dependencyInventorySha256"]:
        raise ValueError("Package evidence does not match the extracted dependency inventory")
    if evidence["sbom"].get("sha256") != embedded["sbomSha256"]:
        raise ValueError("Package evidence does not match the extracted CycloneDX SBOM")
