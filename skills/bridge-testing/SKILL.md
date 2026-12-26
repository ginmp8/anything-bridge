---
name: bridge-testing
description: Validate Anything Bridge skills and supported fixture workflows, including generated MCP allow/deny cases and missing-runtime behavior. Use for deterministic test runs, package checks, or evidence review.
---

# Bridge testing

## Activation and non-use

Use for local credential-free verification of an existing checkout. Read this skill's [offline contract](references/contract.md) first; when available, use canonical [test instructions](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/roadmap.md#reproduce-the-checks) and [generated stdio test contract](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/generated-mcp-stdio.md#verification-and-remaining-boundaries). If .NET 10, locked dependencies, process launch, or required loopback access is unavailable, report the blocker; do not substitute a live account. Do not weaken assertions or copy raw child/session logs into the package.

## Supported checks

From repository root, the reproducible source checks are:

```sh
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

For the reviewed generated MCP conversion workflow, run:

```sh
dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --reviewed-mcp-tests-only
```

This runs the production stdio server against a disposable local Git repository and credential-free test grant, checking an ungranted denial, exact tool discovery, successful first-parent history, invalid-input denials, and revocation. It is portable to supported Linux Git hosts. The separate `--git-head-e2e` path is Windows-gated and must not be reported as passed on Linux. Neither path proves external client pairing, live GitHub access, or production authorization.

The focused generated .NET stdio fixture uses the actual pinned standard Windows or Debian/Linux host with the official C# MCP client and checks denied and permitted grants, wrong pins, and the fixed invocation. Unsupported platforms deny before process start. Report host evidence only for the platform actually exercised.

The broader credential-free suite also starts its own `fixture/approved` stdio fixture, rejects a repository override, checks that an empty call dispatches once, verifies a redacted backend denial, and covers expired/revoked HTTP clients. Never replace these fixtures with a live account.

For the separate [reviewed OpenAPI GET](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-openapi.md), run `dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --reviewed-openapi-tests-only`. It uses an inert local HTTP fixture and production SDK stdio; verify denied and permitted requests, expiry/revocation, schema drift, closed input, no redirect and bounded output. No external API or credential is required.

For the [reviewed MCP reference adapter](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-mcp-reference.md), run `dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --mcp-reference-import-tests-only`. It uses an inert loopback reference fixture plus production CLI stdio and the official SDK; verify per-client grants, same-session pin checks, structured output, denial before contact for invalid local authority, revocation/removal, bounds and cancellation. It does not prove process authentication or production client pairing.

Run `python3 tests/skills/validate.py` for deterministic skill metadata, package-content, and checked-in workflow evidence. It uses only Python's standard library. Run `python3 tests/skills/package.py bridge-testing /path/to/new/bridge-testing.zip` to export one skill; the destination must not exist. Validate the archive independently with `python3 tests/skills/consume.py bridge-testing /path/to/bridge-testing.zip`; optional `--source-match` compares against the reviewed checkout. Missing checkout or consumer is a prerequisite gap, not permission to install. Archive validation does not install a skill or prove native agent-host activation or acceptance.

## Evidence and versions

Record exact command, exit status, check count, skipped platform cases, and host/runtime. The focused suite may be used as a representative host workflow only when it actually starts the production bridge fixture and checks denied and successful calls. Test flags and supported workflows are defined by the canonical [test Program](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/tests/AnythingBridge.Tests/Program.cs), [generated MCP tests](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/tests/AnythingBridge.Tests/ReviewedMcpConversionTests.cs), and [roadmap evidence](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/roadmap.md). Do not infer behavior from this skill text when source disagrees.
