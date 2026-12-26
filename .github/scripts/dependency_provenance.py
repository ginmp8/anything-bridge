"""Create bounded offline NuGet dependency evidence from an explicit lock and cache."""

import argparse
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import re
import struct
import stat
import sys
import zipfile
import xml.etree.ElementTree as ET

FORMAT = "nuget-dependency-evidence/1"
MAX_LOCK = 2 * 1024 * 1024
MAX_PACKAGE = 128 * 1024 * 1024
MAX_NUSPEC = 1024 * 1024
MAX_METADATA = 64 * 1024
MAX_RECORDS = 512
MAX_ZIP_ENTRIES = 20000
MAX_ZIP_DIRECTORY = 8 * 1024 * 1024
MAX_XML_DEPTH = 64
SEGMENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.+-]{0,127}$")
HASH512 = re.compile(r"^[A-Za-z0-9+/]{86}==$")


class EvidenceError(ValueError):
    pass


def _regular_bytes(path, limit, root=None):
    path = Path(path)
    if root is not None:
        root = Path(root).resolve(strict=True)
        try:
            path.resolve(strict=True).relative_to(root)
        except (ValueError, OSError, RuntimeError) as exc:
            raise EvidenceError(f"path escapes cache root: {path}") from exc
        cursor = root
        try:
            relative = path.absolute().relative_to(root)
            for part in relative.parts:
                cursor = cursor / part
                if stat.S_ISLNK(cursor.lstat().st_mode):
                    raise EvidenceError(f"symlink in cache path: {cursor}")
        except EvidenceError:
            raise
        except (ValueError, OSError, RuntimeError) as exc:
            raise EvidenceError(f"invalid cache path: {path}") from exc
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    directory_fd = None
    try:
        # Refuse a FIFO or symlink before open; O_NONBLOCK and the fstat check
        # also cover a final-component replacement between lstat and open.
        if not stat.S_ISREG(path.lstat().st_mode):
            raise EvidenceError("input must be a regular file")
        if root is not None and os.open in os.supports_dir_fd and hasattr(os, "O_DIRECTORY") and hasattr(os, "O_NOFOLLOW"):
            directory_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
            # Anchor the lookup at the filesystem root to prevent parent-link swaps.
            absolute = path.absolute()
            directory_fd = os.open(absolute.anchor, directory_flags)
            for part in absolute.parts[1:-1]:
                next_fd = os.open(part, directory_flags, dir_fd=directory_fd)
                os.close(directory_fd)
                directory_fd = next_fd
            fd = os.open(absolute.name, flags, dir_fd=directory_fd)
        else:
            fd = os.open(path, flags)
    except OSError as exc:
        raise EvidenceError(f"cannot open regular input: {exc.strerror}") from exc
    finally:
        if directory_fd is not None:
            os.close(directory_fd)
    try:
        info = os.fstat(fd)
        if not stat.S_ISREG(info.st_mode) or info.st_size > limit:
            raise EvidenceError(f"not a bounded regular file: {path}")
        try:
            import fcntl
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
        except ImportError:
            try:
                import msvcrt
                if info.st_size:
                    msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
            except ImportError:
                pass
        except BlockingIOError as exc:
            raise EvidenceError(f"file is busy: {path}") from exc
        with os.fdopen(fd, "rb", closefd=False) as stream:
            data = stream.read(limit + 1)
        if len(data) > limit:
            raise EvidenceError(f"file exceeds byte limit: {path}")
        return data
    finally:
        os.close(fd)


def _safe_segment(value, label):
    if not isinstance(value, str) or not SEGMENT.fullmatch(value) or value in {".", ".."}:
        raise EvidenceError(f"unsafe {label} segment")
    return value


def _json_no_duplicates(data):
    def pairs(items):
        result = {}
        for key, value in items:
            if key in result:
                raise EvidenceError(f"duplicate JSON key: {key}")
            result[key] = value
        return result
    def invalid_constant(_):
        raise EvidenceError("nonfinite JSON constant")
    try:
        return json.loads(data, object_pairs_hook=pairs, parse_constant=invalid_constant)
    except RecursionError as exc:
        raise EvidenceError("JSON nesting exceeds parser limit") from exc


def _xml(data):
    try:
        text = data.decode("utf-8-sig")
    except UnicodeDecodeError as exc:
        raise EvidenceError("nuspec XML must be UTF-8") from exc
    upper = text.upper()
    if "\x00" in text or "<!DOCTYPE" in upper or "<!ENTITY" in upper:
        raise EvidenceError("DTD/entity declarations are forbidden")
    try:
        root = ET.fromstring(text)
    except ET.ParseError as exc:
        raise EvidenceError(f"malformed XML: {exc}") from exc
    stack = [(root, 1)]
    while stack:
        node, depth = stack.pop()
        if depth > MAX_XML_DEPTH:
            raise EvidenceError("XML nesting exceeds limit")
        stack.extend((child, depth + 1) for child in node)
    return root


def _local(tag):
    return tag.rsplit("}", 1)[-1]


def _one(parent, name, required=False):
    found = [child for child in parent if _local(child.tag) == name]
    if len(found) > 1 or (required and len(found) != 1):
        raise EvidenceError(f"duplicate or missing {name} metadata")
    return found[0] if found else None


def _zip_metadata_bounds(data):
    size = len(data)
    tail_offset = max(0, size - 65557)
    tail = data[tail_offset:]
    marker = tail.rfind(b"PK\x05\x06")
    if marker < 0 or len(tail) - marker < 22:
        raise EvidenceError("missing ZIP end record")
    _, disk, cd_disk, disk_count, count, cd_size, cd_offset, comment = struct.unpack_from("<4s4H2LH", tail, marker)
    if marker + 22 + comment != len(tail):
        raise EvidenceError("invalid ZIP end record or trailing bytes")
    if disk or cd_disk or disk_count != count or count == 0xffff or cd_size == 0xffffffff or cd_offset == 0xffffffff:
        raise EvidenceError("multi-disk and ZIP64 metadata are unsupported")
    if count > MAX_ZIP_ENTRIES or cd_size > MAX_ZIP_DIRECTORY or cd_offset + cd_size > tail_offset + marker:
        raise EvidenceError("ZIP central-directory metadata exceeds limits")


def _nuspec(package_path, expected_id, expected_version):
    try:
        package_data = package_path if isinstance(package_path, bytes) else _regular_bytes(package_path, MAX_PACKAGE)
        _zip_metadata_bounds(package_data)
        with zipfile.ZipFile(io.BytesIO(package_data)) as archive:
            infos = archive.infolist()
            if len(infos) > MAX_ZIP_ENTRIES:
                raise EvidenceError("ZIP entry count exceeds limit")
            names = set()
            nuspecs = []
            for info in infos:
                name = info.filename
                if name in names:
                    raise EvidenceError("duplicate ZIP entry name")
                names.add(name)
                parts = name[:-1].split("/") if name.endswith("/") else name.split("/")
                if ("\\" in name or ":" in name or any(ord(char) < 32 for char in name)
                        or any(part in {"", ".", ".."} for part in parts)):
                    raise EvidenceError("unsafe ZIP entry path")
                mode = info.external_attr >> 16
                file_type = stat.S_IFMT(mode)
                if stat.S_ISLNK(mode) or (file_type and file_type not in {stat.S_IFREG, stat.S_IFDIR}):
                    raise EvidenceError("special ZIP entry")
                if info.file_size > MAX_PACKAGE or info.compress_size > MAX_PACKAGE:
                    raise EvidenceError("ZIP entry size exceeds limit")
                if "/" not in name and name.lower().endswith(".nuspec"):
                    nuspecs.append(info)
            if len(nuspecs) != 1 or nuspecs[0].file_size > MAX_NUSPEC:
                raise EvidenceError("expected one bounded top-level nuspec")
            with archive.open(nuspecs[0]) as member:
                nuspec_bytes = member.read(MAX_NUSPEC + 1)
            if len(nuspec_bytes) > MAX_NUSPEC:
                raise EvidenceError("nuspec read exceeded limit")
            root = _xml(nuspec_bytes)
            metadata = _one(root, "metadata", True)
            ident = _one(metadata, "id", True)
            version = _one(metadata, "version", True)
            if (ident.text or "").strip().casefold() != expected_id.casefold():
                raise EvidenceError("nuspec ID does not match lock entry")
            if (version.text or "").strip() != expected_version:
                raise EvidenceError("nuspec version does not match lock entry")
            license_node = _one(metadata, "license")
            license_evidence = {"status": "unknown"}
            if license_node is not None:
                license_type = license_node.attrib.get("type")
                if license_type == "expression":
                    expression = (license_node.text or "").strip()
                    if len(expression) > 4096:
                        raise EvidenceError("license expression exceeds limit")
                    license_evidence = ({"status": "expression", "expression": expression}
                                        if expression else {"status": "unknown"})
                elif license_type == "file":
                    relative = (license_node.text or "").strip()
                    if relative:
                        if relative.startswith("/") or "\\" in relative or any(
                            part in {"", ".", ".."} for part in relative.split("/")
                        ):
                            raise EvidenceError("unsafe nuspec license file path")
                        matches = [i for i in infos if i.filename == relative]
                        if len(matches) != 1 or matches[0].is_dir() or matches[0].file_size > MAX_NUSPEC:
                            raise EvidenceError("license file missing, duplicate, or oversized")
                        with archive.open(matches[0]) as member:
                            license_bytes = member.read(MAX_NUSPEC + 1)
                        if len(license_bytes) > MAX_NUSPEC:
                            raise EvidenceError("license file read exceeded limit")
                        digest = hashlib.sha256(license_bytes).hexdigest()
                        license_evidence = {"status": "file-hash", "sha256": digest}
            return license_evidence
    except (zipfile.BadZipFile, OSError, RuntimeError, EOFError) as exc:
        raise EvidenceError(f"invalid package ZIP: {exc}") from exc


def _hash_file(path, root):
    # Hash and parse the same bounded, containment-checked byte snapshot.
    data = _regular_bytes(path, MAX_PACKAGE, root)
    return data, hashlib.sha512(data).digest()


def build_inventory(lockfile, cache_root, kind):
    if kind not in {"product", "test"}:
        raise EvidenceError("kind must be product or test")
    lock_bytes = _regular_bytes(lockfile, MAX_LOCK)
    try:
        lock = _json_no_duplicates(lock_bytes)
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise EvidenceError("lockfile is not valid UTF-8 JSON") from exc
    if not isinstance(lock, dict) or lock.get("version") != 2 or not isinstance(lock.get("dependencies"), dict):
        raise EvidenceError("expected a version 2 NuGet lockfile")
    root = Path(cache_root).resolve(strict=True)
    if not root.is_dir():
        raise EvidenceError("cache root is not a directory")
    records, projects, seen = [], [], set()
    for target, entries in lock["dependencies"].items():
        if (not isinstance(target, str) or not target or len(target) > 256
                or any(ord(char) < 32 for char in target) or not isinstance(entries, dict)):
            raise EvidenceError("invalid target framework entries")
        for package_id, entry in entries.items():
            if not isinstance(entry, dict):
                raise EvidenceError("invalid lock entry")
            if len(records) + len(projects) >= MAX_RECORDS:
                raise EvidenceError("lock record count exceeds limit")
            if entry.get("type") == "Project":
                if (not isinstance(package_id, str) or not package_id or len(package_id) > 256
                        or any(ord(char) < 32 for char in package_id)):
                    raise EvidenceError("invalid project entry ID")
                projects.append({"target": target, "id": package_id, "kind": "project", "hash": None})
                continue
            if entry.get("type") not in {"Direct", "Transitive", "CentralTransitive"}:
                raise EvidenceError("unsupported lock entry type")
            package_id = _safe_segment(package_id, "package ID")
            version = _safe_segment(entry.get("resolved"), "resolved version")
            key = (target, package_id.casefold())
            if key in seen:
                raise EvidenceError("duplicate package ID in target")
            seen.add(key)
            records.append((target, package_id, version, entry))
            if len(records) + len(projects) > MAX_RECORDS:
                raise EvidenceError("lock record count exceeds limit")

    result = []
    for target, package_id, version, entry in records:
        lower_id, lower_version = package_id.lower(), version.lower()
        directory = root / lower_id / lower_version
        archive = directory / f"{lower_id}.{lower_version}.nupkg"
        package_data, raw_hash = _hash_file(archive, root)
        sidecar_path = Path(str(archive) + ".sha512")
        sidecar_data = None
        try:
            sidecar_path.lstat()
        except FileNotFoundError:
            pass
        else:
            sidecar_data = _regular_bytes(sidecar_path, 256, root)
        sidecar = None
        sidecar_status = "missing" if sidecar_data is None else "valid"
        try:
            if sidecar_data is not None:
                sidecar = base64.b64decode(sidecar_data.strip(), validate=True)
        except (ValueError, base64.binascii.Error):
            sidecar_status = "invalid"
        if sidecar is not None and len(sidecar) != 64:
            sidecar, sidecar_status = None, "invalid"
        metadata_data = _regular_bytes(directory / ".nupkg.metadata", MAX_METADATA, root)
        try:
            metadata = _json_no_duplicates(metadata_data)
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise EvidenceError("invalid .nupkg.metadata JSON") from exc
        cached_content = metadata.get("contentHash") if isinstance(metadata, dict) else None
        if not isinstance(cached_content, str):
            raise EvidenceError("missing cached metadata contentHash")
        lock_content = entry.get("contentHash")
        if not isinstance(lock_content, str) or not HASH512.fullmatch(lock_content):
            raise EvidenceError("invalid lock contentHash")
        if not HASH512.fullmatch(cached_content):
            raise EvidenceError("invalid cached metadata contentHash")
        dependencies = entry.get("dependencies", {})
        if not isinstance(dependencies, dict):
            raise EvidenceError("invalid dependency edge map")
        known = {p.casefold() for t, p, _, _ in records if t == target}
        for name in dependencies:
            _safe_segment(name, "dependency ID")
        edges = sorted(name for name in dependencies if name.casefold() in known)
        unresolved_edges = sorted(name for name in dependencies if name.casefold() not in known)
        license_evidence = _nuspec(package_data, package_id, version)
        result.append({
            "target": target, "id": package_id, "resolvedVersion": version,
            "relationship": entry["type"].lower(), "dependencies": edges,
            "unresolvedOrProjectDependencies": unresolved_edges,
            "lockContentHash": lock_content,
            "cachedMetadataContentHash": cached_content,
            "archiveSha512": base64.b64encode(raw_hash).decode("ascii"),
            "cachedArchiveSha512": base64.b64encode(sidecar).decode("ascii") if sidecar is not None else None,
            "cacheSidecarStatus": sidecar_status,
            "archiveHashMatchesCacheSidecar": raw_hash == sidecar if sidecar is not None else None,
            "cachedContentHashMatchesLock": lock_content == cached_content if lock_content is not None else None,
            "license": license_evidence,
        })
    result.sort(key=lambda x: (x["target"], x["id"].casefold(), x["id"], x["resolvedVersion"]))
    projects.sort(key=lambda x: (x["target"], x["id"].casefold(), x["id"]))
    return {"format": FORMAT, "kind": kind, "packages": result, "projects": projects,
            "assurance": "dependency evidence only; archive hash, cached hashes, and license metadata are observations, not signature, integrity, vulnerability, or legal verification"}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--lockfile", required=True, type=Path)
    parser.add_argument("--cache-root", required=True, type=Path)
    parser.add_argument("--kind", choices=("product", "test"), required=True)
    args = parser.parse_args(argv)
    try:
        inventory = build_inventory(args.lockfile, args.cache_root, args.kind)
    except EvidenceError as exc:
        print(f"dependency provenance: {exc}", file=sys.stderr)
        return 2
    sys.stdout.write(json.dumps(inventory, sort_keys=True, separators=(",", ":")) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
