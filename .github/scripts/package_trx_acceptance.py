"""Run the small, fixed TRX witness against a verified packaged CLI."""

import json
import os
from pathlib import Path
import subprocess
import tempfile


_TEST_NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
_INPUT = f'<TestRun xmlns="{_TEST_NAMESPACE}"><ResultSummary outcome="Completed"><Counters total="3" executed="2" passed="1" failed="1"/></ResultSummary></TestRun>\n'
_INVALID_INPUT = f'<TestRun xmlns="{_TEST_NAMESPACE}"><ResultSummary outcome="Completed"><Counters total="3" executed="2" passed="2" failed="1"/></ResultSummary></TestRun>\n'
_EXPECTED = {"outcome": "Completed", "counters": {"total": 3, "executed": 2, "passed": 1, "failed": 1}}
_MAX_OUTPUT = 4096


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate JSON field")
        result[key] = value
    return result


def _exact_contract(value) -> bool:
    if type(value) is not dict or set(value) != {"outcome", "counters"}:
        return False
    if type(value["outcome"]) is not str or value["outcome"] != "Completed":
        return False
    counters = value["counters"]
    return (
        type(counters) is dict
        and set(counters) == {"total", "executed", "passed", "failed"}
        and all(type(counters[key]) is int for key in counters)
        and counters == _EXPECTED["counters"]
    )


def verify_packaged_trx(executable: Path) -> None:
    """Require exact success and safe rejection from two fixed CLI invocations."""
    try:
        def invoke(input_text):
            with tempfile.TemporaryDirectory(prefix="anything-bridge-trx-") as temporary:
                root = Path(temporary)
                cwd = root / "cwd"
                home = root / "home"
                cwd.mkdir()
                home.mkdir()
                env = {
                    "PATH": os.defpath,
                    "HOME": str(home),
                    "TMPDIR": str(root),
                    "TMP": str(root),
                    "TEMP": str(root),
                    "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                }
                if os.name == "nt" and os.environ.get("SystemRoot"):
                    env["SystemRoot"] = os.environ["SystemRoot"]
                return subprocess.run(
                    [str(executable), "inventory", "dotnet-trx"],
                    cwd=cwd,
                    env=env,
                    input=input_text,
                    capture_output=True,
                    text=True,
                    timeout=30,
                    check=False,
                    shell=False,
                )

        result = invoke(_INPUT)
        if (
            result.returncode != 0
            or result.stderr != ""
            or len(result.stdout) > _MAX_OUTPUT
            or not result.stdout.endswith("\n")
        ):
            raise ValueError("witness process result rejected")
        observed = json.loads(result.stdout, object_pairs_hook=_unique_object)
        if not _exact_contract(observed):
            raise ValueError("witness JSON contract rejected")
        rejected = invoke(_INVALID_INPUT)
        if rejected.returncode != 2 or rejected.stdout != "" or rejected.stderr != "Invalid .NET test receipt inventory input.\n":
            raise ValueError("witness rejection contract rejected")
    except (OSError, subprocess.SubprocessError, ValueError, json.JSONDecodeError):
        raise ValueError("Packaged CLI dotnet-trx witness failed") from None
