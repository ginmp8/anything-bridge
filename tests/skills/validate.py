#!/usr/bin/env python3
"""Dependency-free deterministic checks for the portable Anything Bridge skills."""

from __future__ import annotations

import io
import re
import stat
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SKILLS = (
    "anything-bridge",
    "cli-discovery",
    "mcp-generator",
    "bridge-security",
    "bridge-testing",
    "bridge-runtime",
)
EXPECTED_FILES = {"SKILL.md", "agents/openai.yaml"}
LINK = re.compile(r"\[[^\]]+\]\(([^)]+)\)")
FRONTMATTER = re.compile(
    r"\A---\nname: ([a-z0-9-]+)\ndescription: ([^\n]+)\n---\n", re.MULTILINE
)

EVIDENCE = {
    "anything-bridge": (
        "src/AnythingBridge.Cli/Program.cs",
        ("discover gh", "register gh", "inspect-gh", "repo-view", "serve-stdio", "serve-http", "generate mcp"),
    ),
    "cli-discovery": (
        "docs/command-schema-inventory.md",
        ("command-schema detect --executable", "--confirm-code-execution", "--reviewed"),
    ),
    "mcp-generator": (
        "docs/generated-mcp-stdio.md",
        (
            "anything generate mcp gh",
            "anything generate mcp dotnet",
            "anything generate mcp git <absolute-schema-registry-file> <schema-id>",
        ),
    ),
    "bridge-security": (
        "docs/generated-mcp-stdio.md",
        ("ANYTHING_BRIDGE_STDIO_TOKEN", "exact binding", "do not grant access"),
    ),
    "bridge-testing": (
        "docs/roadmap.md",
        (
            "dotnet restore AnythingBridge.slnx --locked-mode",
            "dotnet build AnythingBridge.slnx --no-restore --configuration Release",
            "dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release",
        ),
    ),
    "bridge-runtime": (
        "docs/generated-mcp-stdio.md",
        (
            "serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata>",
            "distinct opt-in contract",
            "standard Git host",
            "standard Windows or Debian/Linux host",
            "Unsupported platforms fail",
        ),
    ),
}


def require(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def package_bytes() -> bytes:
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_STORED) as archive:
        for skill in SKILLS:
            for relative in sorted(EXPECTED_FILES):
                path = ROOT / "skills" / skill / relative
                info = zipfile.ZipInfo(f"{skill}/{relative}", date_time=(1980, 1, 1, 0, 0, 0))
                info.create_system = 3
                info.external_attr = (stat.S_IFREG | 0o644) << 16
                archive.writestr(info, path.read_bytes())
    return output.getvalue()


def main() -> None:
    checks = 0
    for skill in SKILLS:
        directory = ROOT / "skills" / skill
        require(directory.is_dir(), f"missing skill directory: {skill}")
        checks += 1
        actual_files = {path.relative_to(directory).as_posix() for path in directory.rglob("*") if path.is_file()}
        require(actual_files == EXPECTED_FILES, f"unexpected package files for {skill}: {sorted(actual_files)}")
        require(not any(path.is_symlink() for path in directory.rglob("*")), f"symlink in package: {skill}")
        checks += 2

        text = (directory / "SKILL.md").read_text(encoding="utf-8")
        match = FRONTMATTER.match(text)
        require(match is not None, f"invalid frontmatter shape: {skill}")
        require(match.group(1) == skill and match.group(2).strip(), f"metadata name/description mismatch: {skill}")
        checks += 2
        activation = "## Activation and boundaries" if skill == "anything-bridge" else "## Activation and non-use"
        require(activation in text, f"missing activation/non-use guidance: {skill}")
        require(any(heading in text for heading in ("## Version", "## Evidence and versions")),
                f"missing version/limitation section: {skill}")
        checks += 2

        for target in LINK.findall(text):
            require(not target.startswith(("/", "file:")), f"non-portable absolute reference in {skill}: {target}")
            resolved = (directory / target.split("#", 1)[0]).resolve()
            require(resolved.is_relative_to(ROOT) and resolved.is_file(), f"broken or escaping reference in {skill}: {target}")
            checks += 1

        interface = (directory / "agents/openai.yaml").read_text(encoding="utf-8")
        require(interface.startswith("interface:\n"), f"invalid UI metadata root: {skill}")
        for key in ("display_name", "short_description", "default_prompt"):
            require(re.search(rf"^  {key}: \"[^\"\n]+\"$", interface, re.MULTILINE) is not None,
                    f"missing/invalid UI metadata {key}: {skill}")
            checks += 1

        evidence_path, snippets = EVIDENCE[skill]
        evidence = (ROOT / evidence_path).read_text(encoding="utf-8")
        for snippet in snippets:
            require(snippet in evidence, f"declared workflow not found in {evidence_path}: {snippet}")
            checks += 1

    first = package_bytes()
    second = package_bytes()
    require(first == second, "package archive bytes are not deterministic")
    checks += 1
    with zipfile.ZipFile(io.BytesIO(first)) as archive:
        names = set(archive.namelist())
        expected = {f"{skill}/{relative}" for skill in SKILLS for relative in EXPECTED_FILES}
        require(names == expected, "package archive has missing or extra entries")
        for name in sorted(expected):
            source = ROOT / "skills" / name
            require(archive.read(name) == source.read_bytes(), f"packaged bytes differ: {name}")
            checks += 1
        checks += 1

    print(f"Skill validation passed: {checks} checks, {len(SKILLS)} skills, deterministic archive.")


if __name__ == "__main__":
    main()
