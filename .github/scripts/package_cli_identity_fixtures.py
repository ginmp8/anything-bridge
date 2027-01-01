"""Inert positive and negative checks for the executable identity contract."""
import json
from package_cli_identity import verify_version_output

def run_identity_fixtures() -> None:
    commit = "a" * 40
    identity = {"product": "anything-bridge", "releaseStatus": "unreleased", "buildCommit": commit}
    valid = json.dumps(identity)
    verify_version_output(valid, commit)
    for candidate in (json.dumps(dict(identity, buildCommit="b"*40)),
                      json.dumps(dict(identity, buildCommit=None)),
                      json.dumps(dict(identity, releaseStatus="released")),
                      json.dumps(dict(identity, extra=True)),
                      valid[:-1] + ', "buildCommit": "' + commit + '"}',
                      "not JSON", " " * 2049):
        try:
            verify_version_output(candidate, commit)
        except ValueError:
            continue
        raise AssertionError("Invalid build identity was accepted")
    try:
        verify_version_output(valid, "unknown")
    except ValueError:
        pass
    else:
        raise AssertionError("Invalid expected SHA was accepted")
    print("Package executable identity fixtures: 9 passed")

if __name__ == "__main__":
    run_identity_fixtures()
