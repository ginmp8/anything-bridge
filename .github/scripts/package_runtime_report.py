"""Print declared runtime-pack metadata from two local package JSON files."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import stat
import sys

from package_evidence import DEPENDENCY_MANIFEST_NAME

RUNTIME_CONFIG_NAME = "AnythingBridge.Cli.runtimeconfig.json"
_MAX_METADATA_BYTES = 4 * 1024 * 1024


def _file_identity(info: os.stat_result) -> tuple[int, int, int, int, int]:
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns


def _cross_api_identity(info: os.stat_result) -> tuple[int, int, int, int, int]:
    # Python 3.12 does not guarantee a nonzero Windows inode. st_birthtime_ns
    # may be unavailable when the system cannot provide it, so it is not a
    # fallback identity; ctime differs across Windows stat APIs (CPython #157671).
    return info.st_dev, info.st_ino, info.st_mode, info.st_size, info.st_mtime_ns


def _is_windows() -> bool:
    return sys.platform == "win32"


def _unique_fields(items: list[tuple[str, object]]) -> dict:
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError("Metadata contains duplicate JSON fields")
        result[key] = value
    return result


def _reject_nonfinite(_value: str) -> None:
    raise ValueError("Metadata contains a nonstandard JSON number")


def _read_local_json(directory: Path, filename: str) -> dict:
    path = directory / filename
    try:
        named = path.lstat()
    except OSError as error:
        raise ValueError(f"Cannot access {filename}") from error
    if not stat.S_ISREG(named.st_mode):
        raise ValueError(f"{filename} must be a regular non-symlink file")
    if named.st_size > _MAX_METADATA_BYTES:
        raise ValueError(f"{filename} exceeds the {_MAX_METADATA_BYTES}-byte metadata bound")

    flags = (os.O_RDONLY | getattr(os, "O_CLOEXEC", 0)
             | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))
    try:
        descriptor = os.open(path, flags)
        with os.fdopen(descriptor, "rb") as stream:
            opened = os.fstat(stream.fileno())
            windows = _is_windows()
            if windows and any(
                getattr(info, "st_ino", 0) == 0 or getattr(info, "st_dev", 0) == 0
                for info in (named, opened)
            ):
                raise ValueError(f"Cannot safely read {filename}")
            named_identity = _cross_api_identity(named) if windows else _file_identity(named)
            opened_identity = _cross_api_identity(opened) if windows else _file_identity(opened)
            if (
                not stat.S_ISREG(opened.st_mode)
                or named_identity != opened_identity
                or opened.st_size > _MAX_METADATA_BYTES
            ):
                identity_fields = (
                    ("st_dev", "st_ino", "st_mode", "st_size", "st_mtime_ns") if windows
                    else ("st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns")
                )
                differing_fields = [
                    field
                    for field, named_value, opened_value in zip(
                        identity_fields, named_identity, opened_identity,
                    )
                    if named_value != opened_value
                ]
                field_detail = ", ".join(differing_fields) or "no differing tuple fields (other checks failed)"
                python_version = ".".join(str(part) for part in sys.version_info[:3])
                raise ValueError(
                    f"{filename} is not a stable bounded regular file "
                    f"(differing stat fields: {field_detail}; Python {python_version} on {sys.platform})"
                )
            payload = stream.read(_MAX_METADATA_BYTES + 1)
            finished = os.fstat(stream.fileno())
            named_after = os.lstat(path) if windows else None
            if windows and any(
                getattr(info, "st_ino", 0) == 0 or getattr(info, "st_dev", 0) == 0
                for info in (finished, named_after)
            ):
                raise ValueError(f"Cannot safely read {filename}")
    except OSError as error:
        raise ValueError(f"Cannot safely read {filename}") from error

    if (
        len(payload) > _MAX_METADATA_BYTES
        or len(payload) != opened.st_size
        or _file_identity(opened) != _file_identity(finished)
        or (windows and (
            not stat.S_ISREG(named_after.st_mode)
            or _file_identity(named) != _file_identity(named_after)
            or _cross_api_identity(named_after) != _cross_api_identity(finished)
        ))
    ):
        raise ValueError(f"{filename} changed or exceeded its metadata bound while being read")
    try:
        value = json.loads(payload.decode("utf-8"), object_pairs_hook=_unique_fields,
                           parse_constant=_reject_nonfinite)
    except (UnicodeDecodeError, json.JSONDecodeError, RecursionError) as error:
        raise ValueError(f"{filename} is not valid UTF-8 JSON") from error
    if not isinstance(value, dict):
        raise ValueError(f"{filename} must contain a JSON object")
    return value


def _required_string(value: object, description: str) -> str:
    if not isinstance(value, str) or not value or value.strip() != value or not value.isprintable():
        raise ValueError(f"Missing or malformed {description}")
    return value


def _runtime_packs(dependencies: dict) -> tuple[str, list[dict[str, str]]]:
    runtime_target_value = dependencies.get("runtimeTarget")
    if not isinstance(runtime_target_value, dict):
        raise ValueError("Dependency manifest has no selected runtime target")
    runtime_target = _required_string(runtime_target_value.get("name"), "selected runtime target")

    targets = dependencies.get("targets")
    if not isinstance(targets, dict) or not isinstance(targets.get(runtime_target), dict):
        raise ValueError("Dependency manifest is missing its selected runtime target")
    libraries = dependencies.get("libraries")
    if not isinstance(libraries, dict):
        raise ValueError("Dependency manifest has no library metadata")

    selected_libraries = targets[runtime_target]
    runtime_packs: list[dict[str, str]] = []
    for library_name, target_record in selected_libraries.items():
        _required_string(library_name, "selected target library name")
        if not isinstance(target_record, dict):
            raise ValueError(f"Malformed selected target library record: {library_name}")
        library = libraries.get(library_name)
        if not isinstance(library, dict):
            raise ValueError(f"Selected target library has no metadata: {library_name}")
        library_type = _required_string(library.get("type"), f"library type for {library_name}")
        if library_type != "runtimepack":
            continue

        if library_name.count("/") != 1:
            raise ValueError(f"Runtime-pack library has no id/version pair: {library_name}")
        package_name, version = library_name.split("/", 1)
        if (
            not package_name
            or not version
            or any(character.isspace() for character in package_name)
            or any(character.isspace() for character in version)
        ):
            raise ValueError(f"Runtime-pack library has no id/version pair: {library_name}")
        runtime_packs.append({"name": package_name, "version": version})

    if not runtime_packs:
        raise ValueError("Selected runtime target has no runtime-pack library metadata")
    runtime_packs.sort(key=lambda package: (package["name"].casefold(), package["name"], package["version"]))
    return runtime_target, runtime_packs


def _included_frameworks(runtime_config: dict) -> list[dict[str, str]]:
    if set(runtime_config) != {"runtimeOptions"}:
        raise ValueError("Unexpected runtime configuration structure")
    options = runtime_config.get("runtimeOptions")
    if (
        not isinstance(options, dict)
        or not {"tfm", "includedFrameworks"}.issubset(options)
        or not set(options).issubset({"tfm", "includedFrameworks", "configProperties"})
    ):
        raise ValueError("Runtime configuration is not the expected self-contained .NET configuration")
    if options.get("tfm") != "net10.0":
        raise ValueError("Runtime configuration does not target net10.0")
    if "configProperties" in options and not isinstance(options["configProperties"], dict):
        raise ValueError("Runtime configuration contains malformed configProperties")

    included = options.get("includedFrameworks")
    if not isinstance(included, list) or not included:
        raise ValueError("Runtime configuration has no included framework metadata")
    frameworks = []
    for item in included:
        if not isinstance(item, dict) or set(item) != {"name", "version"}:
            raise ValueError("Runtime configuration contains malformed included framework metadata")
        frameworks.append({
            "name": _required_string(item.get("name"), "included framework name"),
            "version": _required_string(item.get("version"), "included framework version"),
        })
    frameworks.sort(key=lambda framework: (framework["name"].casefold(), framework["name"], framework["version"]))
    return frameworks


def runtime_pack_report(directory: Path) -> dict:
    try:
        directory_info = directory.lstat()
    except OSError as error:
        raise ValueError("Metadata directory is not accessible") from error
    if not stat.S_ISDIR(directory_info.st_mode):
        raise ValueError("Metadata path must be an explicit non-symlink directory")

    dependencies = _read_local_json(directory, DEPENDENCY_MANIFEST_NAME)
    runtime_config = _read_local_json(directory, RUNTIME_CONFIG_NAME)
    runtime_target, runtime_packs = _runtime_packs(dependencies)
    frameworks = _included_frameworks(runtime_config)
    return {
        "format": "anything-bridge.runtime-pack-report",
        "schemaVersion": 1,
        "runtimeTarget": runtime_target,
        "runtimePacks": runtime_packs,
        "includedFrameworks": frameworks,
        "limitations": [
            "These unsigned JSON declarations are not signed proof.",
            "This report is not a full SBOM.",
            "This report does not establish which runtime is installed.",
            "Runtime-pack RID and framework version declarations are not cross-validated.",
            "This report is not a vulnerability or compliance verdict.",
        ],
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Report declared runtime packs and included frameworks from local package metadata."
    )
    parser.add_argument("directory", type=Path, help="directory containing the two package metadata JSON files")
    arguments = parser.parse_args(argv)
    try:
        report = runtime_pack_report(arguments.directory)
    except ValueError as error:
        print(f"package-runtime-report: {error}", file=sys.stderr)
        return 2
    sys.stdout.write(json.dumps(report, ensure_ascii=False, indent=2, sort_keys=True) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
