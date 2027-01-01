#!/usr/bin/env python3
"""Export one deterministic standalone skill ZIP without overwriting."""

import sys
from pathlib import Path

import validate
from consume import validate_archive


def main() -> None:
    if len(sys.argv) != 3 or sys.argv[1] not in validate.SKILLS:
        raise SystemExit(f"usage: {Path(sys.argv[0]).name} <{'|'.join(validate.SKILLS)}> <new-output.zip>")
    destination = Path(sys.argv[2])
    data = validate.archive_bytes(sys.argv[1])
    validate_archive(data, sys.argv[1])
    with destination.open("xb") as output:
        output.write(data)
    print(f"Exported {sys.argv[1]}: {destination}")


if __name__ == "__main__":
    main()
