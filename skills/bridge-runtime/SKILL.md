---
name: bridge-runtime
description: Diagnose Anything Bridge CLI, .NET SDK, generated stdio, Git, and platform prerequisites without claiming unverified native client pairing. Use when launching an approved local workflow or reporting a missing runtime.
---

# Bridge runtime

## Activation and non-use

Use to check prerequisites for an already authorized local CLI, stdio, or loopback HTTP operation. Read the exact launch contract and run the built-in CLI help before suggesting syntax. A missing CLI, .NET 10 runtime/SDK, pin, catalog, grant, or platform support is a stop condition; report it without installation, automatic registration, or an alternate arbitrary command path.

Do not claim Windows native pairing, external MCP client compatibility, clean-machine installation, or production account success unless that exact path was exercised with evidence. Do not proxy stdio or expose an IPv4-loopback listener to a network.

## Runtime surfaces

- CLI development uses the repository's .NET 10 target and `global.json` SDK selection. The repo can build on supported development hosts when dependencies are available.
- `serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm` needs a trusted local host to launch the process and supply that exact client's credential through protected process environment. It is not remote authentication.
- GH metadata uses a pinned local GH executable and expected active GitHub.com account. A live request needs explicit exact-scope authorization and working account access.
- The generated .NET SDK adapter calls only the pinned standard Windows or Debian/Linux host (`/usr/share/dotnet/dotnet` on Linux). Unsupported platforms deny before process start.
- Generated Git first-parent reads use the standard Git host, a reviewed `git rev-list` schema, a pinned local repository, and an enabled exact scoped grant. Linux support is limited to x64/arm64 with statx support; Windows acceptance is separate.
- `serve-http-scoped` is a loopback endpoint with explicit scoped grants. Use only when the user authorized starting that listener and the local client path is in scope.

The reviewed local OpenAPI stdio server is a separate launch mode; use its explicit review, grant, expiry and local IPv4 requirements in the [canonical contract](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-openapi.md). The [reviewed MCP reference stdio adapter](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-mcp-reference.md) requires an imported exact loopback manifest, a distinct owner-private per-client grant and the matching local launcher credential. Its `--confirm` starts the stdio adapter only; it does not grant tool authority. Identity is self-reported and does not authenticate the reference process.

See this skill's [offline contract](references/contract.md), plus the canonical [generated stdio workflow](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/generated-mcp-stdio.md), [Windows quickstart and boundaries](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/windows-quickstart.md), and [host evidence](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/acceptance-matrix.md). Missing runtime is a denial; no package install or arbitrary shell fallback is supported by this skill.

## Versions and limits

This source snapshot targets .NET 10. Generated contract and Git schema registry are version 1. ServerInfo in the generated stdio fixture reports `0.1.0`; this is not an external compatibility promise. Loopback transport, local stdio, and platform-specific adapter execution have different trust boundaries. Report only the transport and platform actually tested.
