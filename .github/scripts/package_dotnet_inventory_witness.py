"""Independent oracle and bounded witness for packaged CLI .NET inventories."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from unittest.mock import patch


def _inventory_oracle(kind: str, captured: str) -> dict:
    if kind not in {"sdks", "runtimes"} or not captured or len(captured) > 16384:
        raise ValueError("invalid capture")
    entries = []
    seen = set()
    for raw in captured.split("\n"):
        line = raw.removesuffix("\r")
        if not line:
            continue
        try:
            head, bracketed_path = line.rsplit(" [", 1)
        except ValueError:
            raise ValueError("invalid inventory line") from None
        if not bracketed_path.endswith("]"):
            raise ValueError("invalid inventory path")
        path = bracketed_path[:-1]
        parts = head.split(" ")
        if kind == "sdks" and len(parts) == 1:
            version = parts[0]
            key = (version,)
            entry = {"version": version, "basePath": path}
            order = (version, path)
        elif kind == "runtimes" and len(parts) == 2:
            framework, version = parts
            key = (framework, version)
            entry = {"framework": framework, "version": version, "runtimePath": path}
            order = (framework, version, path)
        else:
            raise ValueError("invalid inventory fields")
        if (not version or any(not 33 <= ord(ch) <= 126 for ch in version) or
                (kind == "runtimes" and (not framework or any(not 33 <= ord(ch) <= 126 for ch in framework))) or
                not (path.startswith("/") or (len(path) >= 3 and path[0].isascii() and path[0].isalpha() and path[1] == ":" and path[2] in "\\/")) or
                len(path) > 1024 or "[" in path or "]" in path or
                any(ord(ch) < 32 or ord(ch) == 127 for ch in path) or
                key in seen or len(entries) >= 64):
            raise ValueError("invalid inventory entry")
        seen.add(key)
        entries.append((order, entry))
    if not entries:
        raise ValueError("empty inventory")
    field = "sdks" if kind == "sdks" else "runtimes"
    return {"version": 1, "source": f"dotnet --list-{kind}",
            field: [entry for _, entry in sorted(entries)]}


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate JSON key")
        result[key] = value
    return result


def _check_inventory_result(kind: str, captured: str, result) -> None:
    expected = _inventory_oracle(kind, captured)
    try:
        actual = json.loads(result.stdout, object_pairs_hook=_unique_object)
    except (json.JSONDecodeError, TypeError, ValueError):
        raise SystemExit("Extracted CLI .NET inventory contract failed") from None
    field = "sdks" if kind == "sdks" else "runtimes"
    keys = {"version", "basePath"} if kind == "sdks" else {"framework", "version", "runtimePath"}
    if (result.returncode != 0 or result.stderr or not isinstance(actual, dict) or
            set(actual) != {"version", "source", field} or type(actual.get("version")) is not int or
            actual["version"] != 1 or actual["source"] != f"dotnet --list-{kind}" or
            not isinstance(actual[field], list) or not actual[field] or
            any(not isinstance(item, dict) or set(item) != keys or
                any(type(value) is not str for value in item.values()) for item in actual[field]) or
            actual != expected):
        raise SystemExit("Extracted CLI .NET inventory contract failed")


def _dotnet_capture(dotnet: str, arguments: list[str], cwd: Path, env: dict[str, str]) -> str:
    try:
        result = subprocess.run([dotnet, *arguments], cwd=cwd, env=env, capture_output=True,
                                text=True, encoding="utf-8", errors="strict", timeout=15, check=False)
    except (OSError, subprocess.TimeoutExpired, UnicodeError):
        raise SystemExit("CI .NET inventory capture failed") from None
    if result.returncode != 0 or result.stderr or len(result.stdout) > 16384:
        raise SystemExit("CI .NET inventory capture failed")
    return result.stdout


def _minimal_environment(path: str, home: Path, *, capture: bool, dotnet_root: str = "") -> dict[str, str]:
    env = {"PATH": path, "HOME": str(home), "USERPROFILE": str(home),
           "XDG_CONFIG_HOME": str(home / "config"), "TMP": str(home / "tmp"),
           "TEMP": str(home / "tmp"), "TMPDIR": str(home / "tmp"),
           "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"}
    if capture and dotnet_root:
        env["DOTNET_ROOT"] = dotnet_root
    system_root = os.environ.get("SystemRoot") if os.name == "nt" else None
    if system_root:
        env["SystemRoot"] = system_root
    return env


def run_dotnet_inventory_witness(cli: Path) -> None:
    cli = cli.resolve(strict=True)
    selected = shutil.which("dotnet", path=os.environ.get("PATH"))
    if not selected:
        raise SystemExit("CI .NET inventory capture failed")
    dotnet = str(Path(selected).resolve())
    with tempfile.TemporaryDirectory(prefix="bridge-dotnet-witness-") as temp:
        root = Path(temp)
        capture_home, cli_home = root / "capture-home", root / "cli-home"
        for home in (capture_home, cli_home):
            home.mkdir()
            (home / "config").mkdir()
            (home / "tmp").mkdir()
        capture_env = _minimal_environment(str(Path(dotnet).parent), capture_home,
                                           capture=True, dotnet_root=str(Path(dotnet).parent))
        cli_env = _minimal_environment("", cli_home, capture=False)
        for kind, command in (("sdks", "--list-sdks"), ("runtimes", "--list-runtimes")):
            capture_cwd = root / f"capture-{kind}"
            capture_cwd.mkdir()
            cli_cwd = root / f"cli-{kind}"
            cli_cwd.mkdir()
            captured = _dotnet_capture(dotnet, [command], capture_cwd, capture_env)
            try:
                _inventory_oracle(kind, captured)
            except ValueError:
                raise SystemExit("CI .NET inventory capture failed") from None
            try:
                result = subprocess.run([str(cli), "inventory", f"dotnet-{kind}"], cwd=cli_cwd,
                    env=cli_env, input=captured, capture_output=True, text=True,
                    encoding="utf-8", errors="strict", timeout=15, check=False)
            except (OSError, subprocess.TimeoutExpired, UnicodeError):
                raise SystemExit("Extracted CLI .NET inventory contract failed") from None
            if len(result.stdout) > 16384 or len(result.stderr) > 4096:
                raise SystemExit("Extracted CLI .NET inventory contract failed")
            _check_inventory_result(kind, captured, result)
            malformed = "malformed inventory sentinel\n"
            try:
                denied = subprocess.run([str(cli), "inventory", f"dotnet-{kind}"], cwd=cli_cwd,
                    env=cli_env, input=malformed, capture_output=True, text=True,
                    encoding="utf-8", errors="strict", timeout=15, check=False)
            except (OSError, subprocess.TimeoutExpired, UnicodeError):
                raise SystemExit("Extracted CLI malformed .NET inventory denial failed") from None
            expected_error = f"Invalid {'SDK' if kind == 'sdks' else 'runtime'} inventory input.\n"
            if (len(denied.stdout) > 16384 or len(denied.stderr) > 4096 or denied.returncode != 2 or
                    denied.stdout != "" or denied.stderr != expected_error):
                raise SystemExit("Extracted CLI malformed .NET inventory denial failed")
            if any(cli_cwd.iterdir()):
                raise SystemExit("Extracted CLI .NET inventory created unexpected files")


def run_dotnet_inventory_fixtures() -> None:
    cases = (
        ("sdks", "8.0.100-preview.2.24128.4 [/sdk]\n", {
            "version": 1, "source": "dotnet --list-sdks", "sdks": [
                {"version": "8.0.100-preview.2.24128.4", "basePath": "/sdk"}]}),
        ("runtimes", "Microsoft.NETCore.App 11.0.0-preview.2.24128.4 [/runtime]\n", {
            "version": 1, "source": "dotnet --list-runtimes", "runtimes": [
                {"framework": "Microsoft.NETCore.App", "version": "11.0.0-preview.2.24128.4",
                 "runtimePath": "/runtime"}]}),
    )
    for kind, capture, expected in cases:
        if _inventory_oracle(kind, capture) != expected:
            raise AssertionError(f"{kind} prerelease oracle mismatch")
        _check_inventory_result(kind, capture, subprocess.CompletedProcess([], 0, json.dumps(expected), ""))
        field = "sdks" if kind == "sdks" else "runtimes"
        entry = expected[field][0]
        changed = dict(expected, **{field: [dict(entry, **({"basePath": "/wrong"} if kind == "sdks" else {"runtimePath": "/wrong"}))]})
        variants = [
            dict(expected, version=True), dict(expected, source="wrong"),
            dict(expected, extra=True), {k: v for k, v in expected.items() if k != "source"},
            dict(expected, **{field: []}), changed,
            dict(expected, **{field: [dict(entry, version="wrong")]}),
            dict(expected, **{field: [dict(entry, extra=True)]}),
            dict(expected, **{field: [entry, entry]}),
        ]
        for value in variants:
            try:
                _check_inventory_result(kind, capture, subprocess.CompletedProcess([], 0, json.dumps(value), ""))
            except SystemExit:
                continue
            raise AssertionError(f"{kind} schema mutation accepted")
        duplicate = json.dumps(expected).replace('"version": 1', '"version": 1, "version": 1', 1)
        try:
            _check_inventory_result(kind, capture, subprocess.CompletedProcess([], 0, duplicate, ""))
        except SystemExit:
            pass
        else:
            raise AssertionError(f"{kind} duplicate JSON key accepted")
        for malformed in ("", "not inventory\n", capture + capture):
            try:
                _inventory_oracle(kind, malformed)
            except ValueError:
                continue
            raise AssertionError(f"{kind} malformed capture accepted")
    with patch("subprocess.run", side_effect=subprocess.TimeoutExpired("dotnet", 15)):
        try:
            _dotnet_capture("dotnet", ["--list-sdks"], Path("."), {})
        except SystemExit:
            pass
        else:
            raise AssertionError("capture timeout accepted")
    with patch.dict(os.environ, {"API_KEY": "fixture", "PRIVATE_KEY": "fixture", "SystemRoot": "fixture"}, clear=True):
        capture_env = _minimal_environment("fixture-sdk", Path("fixture-home"), capture=True, dotnet_root="fixture-sdk")
        cli_env = _minimal_environment("", Path("fixture-home"), capture=False)
        if {"API_KEY", "PRIVATE_KEY"}.intersection(capture_env) or {"API_KEY", "PRIVATE_KEY", "DOTNET_ROOT"}.intersection(cli_env):
            raise AssertionError("inventory witness environment leaked an unexpected key")
        if ("SystemRoot" in cli_env) != (os.name == "nt"):
            raise AssertionError("inventory witness SystemRoot platform mismatch")
    print("Package .NET inventory witness fixtures passed")


if __name__ == "__main__":
    run_dotnet_inventory_fixtures()
