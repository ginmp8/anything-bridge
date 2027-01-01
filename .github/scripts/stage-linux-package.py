"""Verify a workflow artifact and install it into a fresh local side-by-side path."""

import argparse
from pathlib import Path
import platform

from linux_package_staging import stage_package


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifact_directory", type=Path)
    parser.add_argument("build_sha")
    parser.add_argument("target", type=Path, help="fresh absolute child path of an owner-owned mode 0700 directory")
    arguments = parser.parse_args()
    if platform.system() != "Linux" or platform.machine() not in {"x86_64", "amd64"}:
        parser.error("local package staging requires Linux x64")
    try:
        stage_package(arguments.artifact_directory, arguments.build_sha, arguments.target)
    except (OSError, RuntimeError, ValueError) as error:
        parser.error(str(error))
    print(f"Verified Linux x64 package staged at {arguments.target}")
    print(
        f"Unsigned consistency verified for build {arguments.build_sha} on linux-x64; "
        "this does not authenticate the publisher or establish a release."
    )


if __name__ == "__main__":
    main()
