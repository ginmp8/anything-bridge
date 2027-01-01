#!/usr/bin/env python3
"""Independently validate a bounded standalone skill ZIP without executing it."""

import argparse
import io
import re
import stat
import tempfile
import zipfile
from pathlib import Path
from urllib.parse import urlparse

SKILLS = ("anything-bridge", "cli-discovery", "mcp-generator", "bridge-security", "bridge-testing", "bridge-runtime")
FILES = {"SKILL.md", "agents/openai.yaml", "references/contract.md"}
LINK = re.compile(r"\[[^\]]+\]\(([^)]+)\)")
MAX_ARCHIVE = 256 * 1024
MAX_MEMBER = 64 * 1024


def validate_archive(data: bytes, skill: str) -> None:
    if skill not in SKILLS or not 0 < len(data) <= MAX_ARCHIVE:
        raise ValueError("unknown skill or archive outside size limits")
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        members = archive.infolist()
        expected = {f"{skill}/{item}" for item in FILES}
        if len(members) != len(expected) or {m.filename for m in members} != expected:
            raise ValueError("archive members differ from exact standalone skill contract")
        with tempfile.TemporaryDirectory() as temp:
            skill_root = Path(temp) / skill
            skill_root.mkdir()
            for member in members:
                if (member.orig_filename != member.filename or member.create_system != 3 or
                        stat.S_IFMT(member.external_attr >> 16) != stat.S_IFREG or
                        member.compress_type != zipfile.ZIP_STORED or member.flag_bits & 1 or
                        not 0 < member.file_size <= MAX_MEMBER or member.compress_size != member.file_size):
                    raise ValueError("archive member is not a bounded ordinary stored file")
                relative = member.filename.split("/", 1)[1]
                destination = skill_root / relative
                destination.parent.mkdir(parents=True, exist_ok=True)
                with archive.open(member) as stream:
                    content = stream.read(MAX_MEMBER + 1)
                    if len(content) != member.file_size or len(content) > MAX_MEMBER:
                        raise ValueError("archive member size mismatch")
                destination.write_bytes(content)
            metadata = (skill_root / "SKILL.md").read_text(encoding="utf-8")
            if not re.match(r"\A---\nname: " + re.escape(skill) + r"\ndescription: [^\n]+\n---\n", metadata):
                raise ValueError("skill metadata does not match expected identity")
            for markdown in skill_root.rglob("*.md"):
                for target in LINK.findall(markdown.read_text(encoding="utf-8")):
                    parsed = urlparse(target)
                    if parsed.scheme or parsed.netloc:
                        if parsed.scheme != "https" or not parsed.netloc:
                            raise ValueError(f"non-HTTPS external link: {target}")
                        continue
                    linked = (markdown.parent / target.split("#", 1)[0]).resolve()
                    if not linked.is_relative_to(skill_root.resolve()) or not linked.is_file():
                        raise ValueError(f"broken or escaping link: {target}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("skill", choices=SKILLS)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--source-match", action="store_true", help="also compare against the reviewed checkout")
    args = parser.parse_args()
    if not stat.S_ISREG(args.archive.lstat().st_mode):
        raise ValueError("archive must be an ordinary file")
    with args.archive.open("rb") as stream:
        data = stream.read(MAX_ARCHIVE + 1)
    validate_archive(data, args.skill)
    if args.source_match:
        from validate import archive_bytes
        if data != archive_bytes(args.skill):
            raise ValueError("archive bytes do not match the reviewed source checkout")
    print(f"Standalone skill archive passed: {args.skill}, {len(FILES)} members.")


if __name__ == "__main__":
    main()
