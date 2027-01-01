"""Map Actions and native macOS architecture names to supported .NET RIDs."""


def runtime_identifier(runner_arch: str, machine: str, system: str) -> str:
    if system != "Darwin":
        raise ValueError("macOS package consumer requires a native Darwin host")
    mapping = {"ARM64": ("arm64", "osx-arm64"), "X64": ("x86_64", "osx-x64")}
    if runner_arch not in mapping:
        raise ValueError(f"Unsupported macOS runner architecture: {runner_arch}")
    expected_machine, rid = mapping[runner_arch]
    if machine.lower() != expected_machine:
        raise ValueError("macOS runner architecture does not match its native machine")
    return rid
