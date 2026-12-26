"""Passively recheck a private Linux x64 package stage against its artifact."""

import argparse
from pathlib import Path
import platform

from linux_package_staging import recheck_staged_package


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifact_directory", type=Path)
    parser.add_argument("build_sha")
    parser.add_argument("stage", type=Path, help="existing absolute owner-owned mode 0700 stage directory")
    arguments = parser.parse_args()
    if platform.system() != "Linux" or platform.machine() not in {"x86_64", "amd64"}:
        parser.error("package recheck requires Linux x64")
    try:
        recheck_staged_package(arguments.artifact_directory, arguments.build_sha, arguments.stage)
    except (OSError, RuntimeError, ValueError) as error:
        parser.error(str(error))
    print(f"Linux x64 stage matches the reviewed artifact: {arguments.stage}")
    print(
        f"Unsigned consistency verified for build {arguments.build_sha} on linux-x64; "
        "this does not authenticate the publisher or establish a release."
    )


if __name__ == "__main__":
    main()
