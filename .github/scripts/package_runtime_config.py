"""Verify the published self-contained .NET runtime configuration."""

import json
from pathlib import Path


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
