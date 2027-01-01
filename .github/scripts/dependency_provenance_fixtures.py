"""Synthetic offline self-checks for dependency_provenance.py."""

import base64
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import zipfile

_SCRIPT = Path(__file__).with_name("dependency_provenance.py")
_SPEC = importlib.util.spec_from_file_location("dependency_provenance", _SCRIPT)
_PROV = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(_PROV)


def _package(root, package_id="Sample.Package", version="1.2.3", license_xml='<license type="expression">MIT</license>', extra=()):
    directory = root / package_id.lower() / version.lower()
    directory.mkdir(parents=True, exist_ok=True)
    archive = directory / f"{package_id.lower()}.{version.lower()}.nupkg"
    nuspec = (f'<?xml version="1.0"?><package><metadata><id>{package_id}</id>'
              f'<version>{version}</version>{license_xml}</metadata></package>').encode()
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as output:
        output.writestr(f"{package_id}.nuspec", nuspec)
        for name, content in extra:
            output.writestr(name, content)
    raw_hash = hashlib.sha512(archive.read_bytes()).digest()
    (directory / ".nupkg.metadata").write_text(json.dumps({"contentHash": base64.b64encode(b"c" * 64).decode()}))
    (Path(str(archive) + ".sha512")).write_text(base64.b64encode(raw_hash).decode())
    return archive, directory


def _lock(path, entries):
    path.write_text(json.dumps({"version": 2, "dependencies": {"net10.0": entries}}))


def _fails(call, contains=None):
    try:
        call()
    except _PROV.EvidenceError as exc:
        assert contains is None or contains in str(exc), str(exc)
    else:
        raise AssertionError("expected EvidenceError")


def run_dependency_provenance_fixtures():
    with tempfile.TemporaryDirectory() as temporary:
        base = Path(temporary)
        cache = base / "cache"
        cache.mkdir()
        _, directory = _package(cache, license_xml='<license type="file">LICENSE.txt</license>',
                                extra=(("LICENSE.txt", b"synthetic license evidence"),))
        entry = {"type": "Direct", "resolved": "1.2.3", "contentHash": base64.b64encode(b"c" * 64).decode(),
                 "dependencies": {"Known.Transitive": "[2.0]", "Unknown.Package": "[9.0]"}}
        transitive = {"type": "CentralTransitive", "resolved": "2.0", "contentHash": base64.b64encode(b"d" * 64).decode()}
        _package(cache, "Known.Transitive", "2.0", '<licenseUrl>https://example.invalid/license</licenseUrl>')
        lock = base / "packages.lock.json"
        _lock(lock, {"Sample.Package": entry, "Known.Transitive": transitive,
                     "Local.Project": {"type": "Project", "resolved": "9.9"}})
        first = _PROV.build_inventory(lock, cache, "product")
        second = _PROV.build_inventory(lock, cache, "product")
        assert first == second
        package = first["packages"][1] if first["packages"][1]["id"] == "Sample.Package" else first["packages"][0]
        assert package["archiveHashMatchesCacheSidecar"] is True
        assert package["cachedContentHashMatchesLock"] is True
        assert package["archiveSha512"] != package["lockContentHash"]
        assert package["license"]["status"] == "file-hash"
        assert first["projects"] == [{"target": "net10.0", "id": "Local.Project", "kind": "project", "hash": None}]
        assert "Unknown.Package" not in package["dependencies"]
        assert package["unresolvedOrProjectDependencies"] == ["Unknown.Package"]
        assert first["packages"][0]["license"] == {"status": "unknown"}
        assert first["packages"][0]["relationship"] == "centraltransitive"

        archive = cache / "sample.package" / "1.2.3" / "sample.package.1.2.3.nupkg"
        sidecar = Path(str(archive) + ".sha512")
        saved = sidecar.read_text()
        sidecar.unlink()
        assert _PROV.build_inventory(lock, cache, "test")["packages"][1]["cacheSidecarStatus"] == "missing"
        sidecar.write_text(base64.b64encode(b"x" * 64).decode())
        assert _PROV.build_inventory(lock, cache, "test")["packages"][1]["archiveHashMatchesCacheSidecar"] is False
        sidecar.write_text(saved)

        mismatch = json.loads(lock.read_text())
        mismatch["dependencies"]["net10.0"]["Sample.Package"]["contentHash"] = base64.b64encode(b"z" * 64).decode()
        lock.write_text(json.dumps(mismatch))
        assert _PROV.build_inventory(lock, cache, "product")["packages"][1]["cachedContentHashMatchesLock"] is False

        _lock(lock, {"Bad/ID": entry})
        _fails(lambda: _PROV.build_inventory(lock, cache, "product"), "unsafe package ID")
        _lock(lock, {"Sample.Package": {**entry, "resolved": "../escape"}})
        _fails(lambda: _PROV.build_inventory(lock, cache, "product"), "unsafe resolved version")

        _package(cache, "Duplicate.Meta", "1.0", extra=())
        duplicate_archive = cache / "duplicate.meta" / "1.0" / "duplicate.meta.1.0.nupkg"
        with zipfile.ZipFile(duplicate_archive, "w") as output:
            output.writestr("a.nuspec", b"<package><metadata><id>Duplicate.Meta</id><id>Duplicate.Meta</id><version>1.0</version></metadata></package>")
        _lock(lock, {"Duplicate.Meta": {"type": "Direct", "resolved": "1.0", "contentHash": entry["contentHash"]}})
        _fails(lambda: _PROV.build_inventory(lock, cache, "product"), "duplicate or missing id")

        deep = "<x>" * (_PROV.MAX_XML_DEPTH + 2) + "</x>" * (_PROV.MAX_XML_DEPTH + 2)
        _fails(lambda: _PROV._xml(deep.encode()), "nesting exceeds")
        _fails(lambda: _PROV._xml(b"<!DOCTYPE x [<!ENTITY y 'z'>]><x>&y;</x>"), "DTD/entity")
        # UTF-16 without a DTD isolates NUL/encoding rejection from the DTD branch.
        _fails(lambda: _PROV._xml("<x/>".encode("utf-16le")), "DTD/entity")
        if hasattr(os, "mkfifo"):
            fifo = base / "fifo"
            os.mkfifo(fifo)
            _fails(lambda: _PROV._regular_bytes(fifo, 32), "regular file")
        with zipfile.ZipFile(base / "windows-path.zip", "w") as output:
            output.writestr("C:escape.nuspec", b"<package/>")
        _fails(lambda: _PROV._nuspec(base / "windows-path.zip", "Escape", "1"), "unsafe ZIP entry path")
        _lock(lock, {"Unsupported": {"type":"Unknown"}})
        _fails(lambda: _PROV.build_inventory(lock, cache, "product"), "unsupported lock entry")
        with zipfile.ZipFile(base / "large.zip", "w") as output:
            output.writestr("huge.nuspec", b"x" * (_PROV.MAX_NUSPEC + 1))
        _fails(lambda: _PROV._nuspec(base / "large.zip", "Huge", "1"), "bounded top-level")
        with zipfile.ZipFile(base / "traversal.zip", "w") as output:
            output.writestr("../escape.nuspec", b"<package/>")
        _fails(lambda: _PROV._nuspec(base / "traversal.zip", "Escape", "1"), "unsafe ZIP entry path")
        old_limit = _PROV.MAX_ZIP_ENTRIES
        _PROV.MAX_ZIP_ENTRIES = 1
        _fails(lambda: _PROV._nuspec(archive, "Sample.Package", "1.2.3"), "central-directory metadata exceeds limits")
        _PROV.MAX_ZIP_ENTRIES = old_limit
        _lock(lock, {"Sample.Package": entry})
        lock.write_text('{"version":2,"version":2,"dependencies":{}}')
        _fails(lambda: _PROV.build_inventory(lock, cache, "product"), "duplicate JSON key")


if __name__ == "__main__":
    run_dependency_provenance_fixtures()
    print("dependency provenance synthetic fixtures: ok")
