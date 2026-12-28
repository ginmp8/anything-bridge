"""Inert fixtures for the packaged dotnet-trx consumer witness."""

import json
import os
from pathlib import Path
import xml.etree.ElementTree as ET
from types import SimpleNamespace
from unittest.mock import patch

from package_trx_acceptance import verify_packaged_trx


VALID = '{"outcome":"Completed","counters":{"total":3,"executed":2,"passed":1,"failed":1}}\n'
NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
INPUT = f'<TestRun xmlns="{NAMESPACE}"><ResultSummary outcome="Completed"><Counters total="3" executed="2" passed="1" failed="1"/></ResultSummary></TestRun>\n'
INVALID_INPUT = f'<TestRun xmlns="{NAMESPACE}"><ResultSummary outcome="Completed"><Counters total="3" executed="2" passed="2" failed="1"/></ResultSummary></TestRun>\n'


def _run(stdout=VALID, stderr="", returncode=0, *, timeout=False, rejected=("", "Invalid .NET test receipt inventory input.\n", 2)):
    calls = []
    responses = [(stdout, stderr, returncode), rejected]
    if timeout:
        responses = [("", "", 0)]

    def fake_run(argv, **kwargs):
        assert Path(kwargs["cwd"]).is_dir()
        assert Path(kwargs["env"]["HOME"]).is_dir()
        assert kwargs["cwd"] != kwargs["env"]["HOME"]
        expected_environment = {"PATH", "HOME", "TMPDIR", "TMP", "TEMP", "DOTNET_CLI_TELEMETRY_OPTOUT"}
        if os.name == "nt" and "SystemRoot" in os.environ:
            expected_environment.add("SystemRoot")
        assert set(kwargs["env"]) == expected_environment
        assert kwargs["env"]["PATH"] == os.defpath
        assert kwargs["env"]["TMPDIR"] == kwargs["env"]["TMP"] == kwargs["env"]["TEMP"]
        calls.append((argv, kwargs))
        if timeout:
            raise __import__("subprocess").TimeoutExpired(argv, kwargs["timeout"])
        expected_input = (INPUT, INVALID_INPUT)[len(calls) - 1]
        assert kwargs["input"] == expected_input
        response = responses[len(calls) - 1]
        return SimpleNamespace(stdout=response[0], stderr=response[1], returncode=response[2])

    with patch("package_trx_acceptance.subprocess.run", fake_run):
        verify_packaged_trx(Path("/package/AnythingBridge.Cli"))
    assert len(calls) == 2
    for argv, options in calls:
        assert argv == [str(Path("/package/AnythingBridge.Cli")), "inventory", "dotnet-trx"]
        assert options["timeout"] == 30
        assert options["capture_output"] is True and options["text"] is True
        assert options["shell"] is False
        assert not Path(options["cwd"]).exists()
        assert not Path(options["env"]["HOME"]).exists()


def _fails(stdout=VALID, stderr="", returncode=0, *, timeout=False, rejected=("", "Invalid .NET test receipt inventory input.\n", 2)):
    try:
        _run(stdout, stderr, returncode, timeout=timeout, rejected=rejected)
    except ValueError as error:
        assert str(error) == "Packaged CLI dotnet-trx witness failed"
    else:
        raise AssertionError("invalid packaged dotnet-trx witness was accepted")


def run_package_trx_acceptance_fixtures() -> None:
    _run()
    cases = [
        json.dumps({"outcome": "Completed", "counters": {"total": 3, "executed": 2, "passed": 1, "failed": 2}}) + "\n",
        json.dumps({"outcome": "Completed", "counters": {"total": 3, "executed": 2, "passed": 1}}) + "\n",
        VALID.replace('"failed":1', '"failed":1,"extra":0'),
        VALID.replace('"outcome":"Completed",', ''),
        VALID.replace('"outcome":"Completed",', '"outcome":"Completed","extra":0,'),
        VALID.replace('"Completed"', '"Failed"'),
        VALID.replace('"passed":1', '"passed":true'),
        VALID.replace('{"outcome":', '{"outcome":"Completed","outcome":'),
        "not json",
        "{}\n{}\n",
        VALID + (" " * 4096),
    ]
    for output in cases:
        _fails(stdout=output)
    _fails(returncode=2)
    _fails(stderr="input must not be echoed")
    _fails(returncode=2, stderr="private fixture input")
    _fails(timeout=True)
    _fails(rejected=("leaked input", "Invalid .NET test receipt inventory input.\n", 2))
    _fails(rejected=("", "private fixture input", 2))
    _fails(rejected=("", "Invalid .NET test receipt inventory input.\n", 0))
    valid_root = ET.fromstring(INPUT)
    invalid_root = ET.fromstring(INVALID_INPUT)
    assert valid_root.tag == invalid_root.tag == f"{{{NAMESPACE}}}TestRun"
    valid_counters = valid_root.find(f".//{{{NAMESPACE}}}Counters")
    invalid_counters = invalid_root.find(f".//{{{NAMESPACE}}}Counters")
    assert valid_counters is not None and invalid_counters is not None
    differences = {key for key in valid_counters.attrib if valid_counters.get(key) != invalid_counters.get(key)}
    assert set(valid_counters.attrib) == set(invalid_counters.attrib) == {"total", "executed", "passed", "failed"}
    assert differences == {"passed"}
    print("Packaged dotnet-trx positive and negative acceptance fixtures passed")


if __name__ == "__main__":
    run_package_trx_acceptance_fixtures()
