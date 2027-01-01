"""Check that the packaged executable reports its embedded build commit."""
import json
import re
from pathlib import Path
import subprocess

def verify_version_output(output: str, expected_commit: str) -> None:
    if re.fullmatch(r"[0-9a-f]{40}", expected_commit) is None:
        raise ValueError("Invalid expected build commit")
    def unique(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError("Duplicate CLI identity field")
            result[key] = value
        return result
    if len(output) > 2048:
        raise ValueError("CLI identity exceeds its output limit")
    try:
        observed = json.loads(output, object_pairs_hook=unique)
    except (json.JSONDecodeError, ValueError) as error:
        raise ValueError("Invalid CLI identity JSON") from error
    if observed != {"product": "anything-bridge", "releaseStatus": "unreleased", "buildCommit": expected_commit}:
        raise ValueError("CLI identity does not match the expected unreleased build commit")

def verify_cli_version(executable: Path, expected_commit: str, env=None) -> None:
    result = subprocess.run([str(executable), "--version"], cwd=executable.parent, env=env,
                            stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=30, check=False)
    if result.returncode != 0:
        raise ValueError("Packaged CLI version command failed")
    verify_version_output(result.stdout, expected_commit)
