"""Inert ZIP extraction regressions; all writes stay in owned temporary storage."""

from __future__ import annotations

from pathlib import Path
import shutil
import stat
import struct
import tempfile
import zipfile

import windows_package_archive as policy
from windows_package_archive import extract_bounded


def _zip(path: Path, entries: list[tuple[str, bytes, int | None]]) -> None:
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for name, payload, kind in entries:
            info = zipfile.ZipInfo(name)
            info.compress_type = zipfile.ZIP_DEFLATED
            if kind is not None:
                info.create_system = 3
                info.external_attr = (kind | 0o644) << 16
            archive.writestr(info, payload)


def _reject(root: Path, label: str, entries: list[tuple[str, bytes, int | None]]) -> None:
    archive = root / f"{label}.zip"
    destination = root / f"out-{label}"
    destination.mkdir()
    _zip(archive, entries)
    try:
        extract_bounded(archive, destination)
    except ValueError:
        if any(destination.iterdir()):
            raise SystemExit(f"Rejected {label} ZIP wrote before full manifest validation")
        return
    raise SystemExit(f"Unsafe {label} ZIP was accepted")


def run_windows_package_fixtures() -> None:
    with tempfile.TemporaryDirectory(prefix="windows-package-fixtures-") as temporary:
        root = Path(temporary)
        valid = root / "valid.zip"
        _zip(valid, [("AnythingBridge.Cli.exe", b"inert", None),
                     ("runtimes/win-x64/native/example.dll", b"nested", None)])
        output = root / "valid-output"
        output.mkdir()
        extract_bounded(valid, output)
        if (output / "runtimes/win-x64/native/example.dll").read_bytes() != b"nested":
            raise SystemExit("Nested producer-layout ZIP fixture did not extract")

        # Exercise the same archive writer/layout used by package-smoke.py.
        producer_tree = root / "producer-tree"
        (producer_tree / "runtimes/win-x64/native").mkdir(parents=True)
        (producer_tree / "AnythingBridge.Cli.exe").write_bytes(b"inert executable bytes")
        (producer_tree / "runtimes/win-x64/native/example.dll").write_bytes(b"inert runtime bytes")
        producer_zip = Path(shutil.make_archive(str(root / "producer-package"), "zip", producer_tree))
        producer_output = root / "producer-output"
        producer_output.mkdir()
        extract_bounded(producer_zip, producer_output)
        if (producer_output / "runtimes/win-x64/native/example.dll").read_bytes() != b"inert runtime bytes":
            raise SystemExit("Producer make_archive ZIP layout did not extract")

        # Causal RED: old extractall ignores the member ceiling; all output is sandboxed.
        legacy = root / "legacy-red.zip"
        _zip(legacy, [(f"f{i}", b"x", None) for i in range(3)])
        old_destination = root / "legacy-destination"
        old_destination.mkdir()
        old_members = policy.MAX_MEMBERS
        policy.MAX_MEMBERS = 2
        try:
            with zipfile.ZipFile(legacy) as archive:
                archive.extractall(old_destination)
            if len(list(old_destination.iterdir())) != 3:
                raise SystemExit("Legacy extractall member-limit RED fixture did not reproduce")
            safe_destination = root / "safe-destination"
            safe_destination.mkdir()
            try:
                extract_bounded(legacy, safe_destination)
            except ValueError:
                pass
            else:
                raise SystemExit("Bounded extractor accepted over-limit ZIP")
            if any(safe_destination.iterdir()):
                raise SystemExit("Bounded extractor wrote before rejecting the member limit")
        finally:
            policy.MAX_MEMBERS = old_members

        bad = [
            ("absolute", [("/outside", b"x", None)]),
            ("drive", [("C:/outside", b"x", None)]),
            ("stream", [("file.txt:payload", b"x", None)]),
            ("reserved", [("nested/CON.txt", b"x", None)]),
            ("reserved-superscript-com", [("COM¹.txt", b"x", None)]),
            ("reserved-superscript-lpt", [("LPT²", b"x", None)]),
            ("reserved-padded", [("CON .txt", b"x", None)]),
            ("alias-leading-space", [(" name/file", b"x", None)]),
            ("alias-dot", [("name./file", b"x", None)]),
            ("alias-space", [("name /file", b"x", None)]),
            ("case-collision", [("Folder/a", b"x", None), ("folder/b", b"y", None)]),
            ("duplicate", [("same", b"x", None), ("same", b"y", None)]),
            ("symlink", [("link", b"target", stat.S_IFLNK)]),
            ("fifo", [("pipe", b"", stat.S_IFIFO)]),
            ("file-parent", [("a", b"x", None), ("a/b", b"y", None)]),
        ]
        for label, entries in bad:
            _reject(root, label, entries)

        # On Windows, the ZIP writer normalizes backslash to slash. Patch both raw
        # filename records after writing so the negative is identical on all hosts.
        backslash = root / "backslash.zip"
        safe_name = b"dir/file"
        raw_name = b"dir\\file"
        _zip(backslash, [(safe_name.decode("ascii"), b"x", None)])
        encoded = backslash.read_bytes()
        if encoded.count(safe_name) != 2 or len(safe_name) != len(raw_name):
            raise SystemExit("Backslash fixture must patch exactly two equal-length filename records")
        backslash.write_bytes(encoded.replace(safe_name, raw_name))
        with zipfile.ZipFile(backslash) as archive:
            members = archive.infolist()
            if len(members) != 1 or members[0].orig_filename != raw_name.decode("ascii"):
                raise SystemExit("Backslash fixture did not preserve the raw archive name")
        destination = root / "out-backslash"
        destination.mkdir()
        try:
            extract_bounded(backslash, destination)
        except ValueError as error:
            if str(error) != f"Unsafe Windows archive member path: {raw_name.decode('ascii')!r}":
                raise SystemExit(f"Backslash fixture reached wrong rejection: {error}") from error
            if any(destination.iterdir()):
                raise SystemExit("Raw backslash rejection wrote before validation")
        else:
            raise SystemExit("Unsafe backslash ZIP was accepted")

        # ZipInfo.filename truncates raw NULs; validate the original central-directory name.
        nul = root / "nul.zip"
        _zip(nul, [("nullXsuffix", b"x", None)])
        nul.write_bytes(nul.read_bytes().replace(b"nullXsuffix", b"null\x00suffix"))
        destination = root / "nul-output"
        destination.mkdir()
        try:
            extract_bounded(nul, destination)
        except ValueError as error:
            if str(error) != "Raw NUL in ZIP member filename":
                raise SystemExit(f"Raw NUL fixture reached wrong rejection: {error}") from error
            if any(destination.iterdir()):
                raise SystemExit("Raw NUL rejection wrote before validation")
        else:
            raise SystemExit("ZIP raw NUL name was accepted")

        too_many = root / "too-many.zip"
        _zip(too_many, [(f"f{i}", b"x", None) for i in range(3)])
        destination = root / "too-many-output"
        destination.mkdir()
        old_members = policy.MAX_MEMBERS
        policy.MAX_MEMBERS = 2
        try:
            try:
                extract_bounded(too_many, destination)
            except ValueError:
                pass
            else:
                raise SystemExit("ZIP member limit was not enforced")
        finally:
            policy.MAX_MEMBERS = old_members

        too_large = root / "too-large.zip"
        _zip(too_large, [("large", b"123456", None)])
        destination = root / "too-large-output"
        destination.mkdir()
        old_bytes = policy.MAX_UNCOMPRESSED_BYTES
        policy.MAX_UNCOMPRESSED_BYTES = 5
        try:
            try:
                extract_bounded(too_large, destination)
            except ValueError:
                pass
            else:
                raise SystemExit("Declared ZIP expanded-byte limit was not enforced")
        finally:
            policy.MAX_UNCOMPRESSED_BYTES = old_bytes

        # Corrupt the central and local declared sizes downward: streaming must detect the excess.
        actual = root / "actual-overrun.zip"
        _zip(actual, [("payload", b"abcdefgh", None)])
        blob = bytearray(actual.read_bytes())
        central = blob.find(b"PK\x01\x02")
        local = blob.find(b"PK\x03\x04")
        if central < 0 or local < 0:
            raise SystemExit("Actual-size fixture could not locate ZIP headers")
        struct.pack_into("<I", blob, central + 24, 4)
        struct.pack_into("<I", blob, local + 22, 4)
        actual.write_bytes(blob)
        destination = root / "actual-overrun-output"
        destination.mkdir()
        try:
            extract_bounded(actual, destination)
        except ValueError:
            pass
        else:
            raise SystemExit("ZIP actual-byte overrun was accepted")

    print("Windows ZIP extraction fixtures passed (inert local fixtures; host-independent path policy)")


if __name__ == "__main__":
    run_windows_package_fixtures()
