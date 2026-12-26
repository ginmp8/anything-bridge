#!/usr/bin/env python3
"""Dependency-free source and standalone skill archive validation."""

from __future__ import annotations

import io
import re
import stat
import tempfile
import zipfile
from pathlib import Path, PurePosixPath
from urllib.parse import urlparse
from consume import validate_archive

ROOT = Path(__file__).resolve().parents[2]
SKILLS = ("anything-bridge", "cli-discovery", "mcp-generator", "bridge-security", "bridge-testing", "bridge-runtime")
EXPECTED_FILES = {"SKILL.md", "agents/openai.yaml", "references/contract.md"}
LINK = re.compile(r"\[[^\]]+\]\(([^)]+)\)")
FRONTMATTER = re.compile(r"\A---\nname: ([a-z0-9-]+)\ndescription: ([^\n]+)\n---\n")
EVIDENCE = {
    "anything-bridge": ("src/AnythingBridge.Cli/Program.cs", ("discover gh", "register gh", "inspect-gh", "repo-view", "serve-stdio", "serve-http", "generate mcp")),
    "cli-discovery": ("docs/command-schema-inventory.md", ("command-schema detect --executable", "--confirm-code-execution", "--reviewed")),
    "mcp-generator": ("docs/generated-mcp-stdio.md", ("anything generate mcp gh", "anything generate mcp dotnet", "anything generate mcp git <absolute-schema-registry-file> <schema-id>")),
    "bridge-security": ("docs/generated-mcp-stdio.md", ("ANYTHING_BRIDGE_STDIO_TOKEN", "exact binding", "do not grant access")),
    "bridge-testing": ("docs/roadmap.md", ("dotnet restore AnythingBridge.slnx --locked-mode", "dotnet build AnythingBridge.slnx --no-restore --configuration Release", "dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release")),
    "bridge-runtime": ("docs/generated-mcp-stdio.md", ("serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata>", "distinct opt-in contract", "standard Git host", "standard Windows or Debian/Linux host", "Unsupported platforms fail")),
}


def require(ok: bool, message: str) -> None:
    if not ok:
        raise AssertionError(message)


def archive_bytes(skill: str) -> bytes:
    require(skill in SKILLS, "unknown skill")
    root = ROOT / "skills" / skill
    require(not root.is_symlink() and not any(p.is_symlink() for p in root.rglob("*")), "symlink in source skill")
    require({p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()} == EXPECTED_FILES, "unexpected source members")
    for relative in EXPECTED_FILES:
        path = root / relative
        require(stat.S_ISREG(path.lstat().st_mode) and 0 < path.stat().st_size <= 65536, "source member outside size or regular-file constraints")
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as archive:
        for relative in sorted(EXPECTED_FILES):
            info = zipfile.ZipInfo(f"{skill}/{relative}", (1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | 0o644) << 16
            archive.writestr(info, (root / relative).read_bytes())
    return out.getvalue()


def validate_names(names: list[str], skill: str) -> None:
    expected = {f"{skill}/{path}" for path in EXPECTED_FILES}
    require(len(names) == len(set(names)), "duplicate archive member")
    for name in names:
        path = PurePosixPath(name)
        require(not path.is_absolute() and "\\" not in name and all(part not in ("", ".", "..") for part in name.split("/")), f"unsafe archive member: {name}")
    require(set(names) == expected, f"missing or extra archive entries for {skill}")


def validate_links(skill_root: Path, skill: str) -> int:
    checks = 0
    for markdown in skill_root.rglob("*.md"):
        for target in LINK.findall(markdown.read_text(encoding="utf-8")):
            parsed = urlparse(target)
            if parsed.scheme or parsed.netloc:
                require(parsed.scheme == "https" and bool(parsed.netloc), f"non-HTTPS external link in {skill}: {target}")
            else:
                path = (markdown.parent / target.split("#", 1)[0]).resolve()
                require(path.is_relative_to(skill_root.resolve()) and path.is_file(), f"broken or escaping reference in {skill}: {target}")
            checks += 1
    return checks


def validate_project_reference(target: str) -> int:
    project = "https://github.com/ginmp8/anything-bridge/"
    for route in ("blob", "tree"):
        if target.startswith(project + route + "/"):
            canonical = project + route + "/feat/anything-bridge-delivery/"
            require(target.startswith(canonical), f"source reference must identify the reviewed PR branch: {target}")
            source = (ROOT / target[len(canonical):].split("#", 1)[0]).resolve()
            require(source.is_relative_to(ROOT) and (source.is_file() if route == "blob" else source.is_dir()),
                    f"missing canonical project reference: {target}")
            return 2
    return 0


def main() -> None:
    checks = 0
    archives = []
    for route in ("blob", "tree"):
        try:
            validate_project_reference(f"https://github.com/ginmp8/anything-bridge/{route}/main/skills/bridge-runtime")
        except AssertionError:
            checks += 1
        else:
            raise AssertionError("reviewed source validator accepted an unmerged main-branch reference")
    for skill in SKILLS:
        directory = ROOT / "skills" / skill
        require(directory.is_dir(), f"missing skill: {skill}")
        actual = {p.relative_to(directory).as_posix() for p in directory.rglob("*") if p.is_file()}
        require(actual == EXPECTED_FILES, f"unexpected source files for {skill}: {sorted(actual)}")
        require(not any(p.is_symlink() for p in directory.rglob("*")), f"symlink in skill: {skill}")
        text = (directory / "SKILL.md").read_text(encoding="utf-8")
        match = FRONTMATTER.match(text)
        require(match is not None and match.group(1) == skill and match.group(2).strip(), f"invalid metadata: {skill}")
        require(any(h in text for h in ("## Activation and boundaries", "## Activation and non-use")), f"missing activation guidance: {skill}")
        require(any(h in text for h in ("## Version", "## Versions and limits", "## Evidence and versions")), f"missing limits/version section: {skill}")
        interface = (directory / "agents/openai.yaml").read_text(encoding="utf-8")
        require(interface.startswith("interface:\n"), f"invalid UI metadata: {skill}")
        for key in ("display_name", "short_description", "default_prompt"):
            require(re.search(rf'^  {key}: "[^"\n]+"$', interface, re.M) is not None, f"missing UI metadata {key}: {skill}")
            checks += 1
        checks += 5 + validate_links(directory, skill)
        for markdown in directory.rglob("*.md"):
            for target in LINK.findall(markdown.read_text(encoding="utf-8")):
                checks += validate_project_reference(target)
        evidence_path, snippets = EVIDENCE[skill]
        evidence = (ROOT / evidence_path).read_text(encoding="utf-8")
        for snippet in snippets:
            require(snippet in evidence, f"workflow evidence missing from {evidence_path}: {snippet}")
            checks += 1
        packed = archive_bytes(skill)
        validate_archive(packed, skill)
        checks += 1
        require(packed == archive_bytes(skill), f"nondeterministic archive: {skill}")
        with zipfile.ZipFile(io.BytesIO(packed)) as archive:
            names = archive.namelist()
            validate_names(names, skill)
            checks += 2
            for name in names:
                relative = name.split("/", 1)[1]
                require(archive.read(name) == (directory / relative).read_bytes(), f"archive bytes differ: {name}")
                checks += 1
            with tempfile.TemporaryDirectory() as temp:
                archive.extractall(temp)
                checks += validate_links(Path(temp) / skill, skill)
        archives.append(packed)

    for bad in ("../escape", "/absolute", "skill\\file", "skill/../escape"):
        try:
            validate_names([bad], "skill")
        except AssertionError:
            checks += 1
        else:
            raise AssertionError(f"unsafe member accepted: {bad}")
    try:
        validate_names(["anything-bridge/SKILL.md", "anything-bridge/SKILL.md"], "anything-bridge")
    except AssertionError:
        checks += 1
    else:
        raise AssertionError("duplicate member accepted")
    try:
        validate_names(["anything-bridge/SKILL.md"], "anything-bridge")
    except AssertionError:
        checks += 1
    else:
        raise AssertionError("missing member accepted")
    try:
        validate_names(sorted([f"anything-bridge/{f}" for f in EXPECTED_FILES] + ["anything-bridge/extra"]), "anything-bridge")
    except AssertionError:
        checks += 1
    else:
        raise AssertionError("extra member accepted")
    # Exercise the real independent validator with malformed archive bytes,
    # rather than only checking a list of names in the producer.
    sample = SKILLS[0]
    prefix = sample + "/"
    with zipfile.ZipFile(io.BytesIO(archives[0])) as valid:
        entries = [(member, valid.read(member)) for member in valid.infolist()]
    def malformed(transform):
        output = io.BytesIO()
        with zipfile.ZipFile(output, "w") as archive:
            for member, payload in transform(entries):
                archive.writestr(member, payload)
        return output.getvalue()
    def bad_member(name, *, mode=stat.S_IFREG | 0o644, size=8):
        info = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
        info.create_system = 3
        info.external_attr = mode << 16
        return info, b"x" * size
    for wrong in (
        malformed(lambda e: e[:-1]),
        malformed(lambda e: e + [bad_member(prefix + "extra")]),
        malformed(lambda e: e[:-1] + [bad_member(prefix + "../escape")]),
        malformed(lambda e: e[:-1] + [bad_member(e[-1][0].filename, mode=stat.S_IFLNK | 0o777)]),
        malformed(lambda e: e[:-1] + [bad_member(e[-1][0].filename, size=65537)]),
        malformed(lambda e: [(m, b"---\nname: wrong\ndescription: inert\n---\n" if m.filename.endswith("SKILL.md") else b) for m, b in e]),
        malformed(lambda e: [(m, b"[escape](../../outside.md)" if m.filename.endswith("contract.md") else b) for m, b in e]),
    ):
        try:
            validate_archive(wrong, sample)
        except ValueError:
            checks += 1
        else:
            raise AssertionError("independent consumer accepted invalid archive")
    try:
        validate_archive(archives[0], SKILLS[1])
    except ValueError:
        checks += 1
    else:
        raise AssertionError("independent consumer accepted wrong skill identity")
    require(len(set(archives)) == len(SKILLS), "unexpected identical skill archives")
    print(f"Skill validation passed: {checks} checks, {len(SKILLS)} standalone deterministic archives.")


if __name__ == "__main__":
    main()
