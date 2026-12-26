# Native Codex skill workflow evidence (#14)

Evidence revision: `bbb3bdb48c7fdd79cc980d1de0d2bd581f2cf3f5`.
Host: Debian Linux, Codex CLI 0.180.0, .NET 10 Release build. Two bounded GPT-6 Luna Low sessions ran on December 26, 2026 UTC. The operator explicitly selected the extracted `bridge-testing` and `bridge-runtime` skills in a disposable project-local `.agents/skills` directory. No global skill installation, real account, external operation, or new authorization grant was used.

## Reproduction and observed results

| Local agent workflow | Observed result |
| --- | --- |
| Export each selected skill with `tests/skills/package.py`, validate the archive with `tests/skills/consume.py --source-match`, and extract in a disposable workspace | Both real archives validated, with their local contract references present. |
| Explicitly read each extracted `SKILL.md` and `references/contract.md` | Both Codex sessions read the four exact project-local files. Automatic skill discovery or activation metadata was not independently established. |
| `dotnet src/AnythingBridge.Cli/bin/Release/net10.0/AnythingBridge.Cli.dll --help` | Exit 0; the real built CLI printed usage. |
| `dotnet run --project tests/AnythingBridge.Tests -c Release --no-build -- --scoped-integration-http-tests-only` | Exit 134 in the first Codex session. Loopback socket creation was denied by the host sandbox; the scoped fixture exited before publishing an endpoint. Do not treat this attempt as a passing HTTP or native MCP client check. |
| Explicitly check an intentionally nonexistent, workspace-local runtime path | Missing prerequisite reported; the agent stopped that scenario without substitution or installation. |
| `dotnet run --project tests/AnythingBridge.Tests -c Release --no-build -- --capability-planner-tests-only` | Exit 0, 38 checks passed in the second Codex session (offline reviewed-candidate selection and negative cases). |
| `dotnet run --project tests/AnythingBridge.Tests -c Release --no-build -- --receipt-capacity-inspection-tests-only` | Exit 0, 87 checks passed in the second Codex session (synthetic capacity, exact schema, isolation and rejection checks). |

The offline alternative used the same Release build and extracted skill files, without changing the sandbox or retrying an ambiguous operation. The fixture tests used disposable local data. The direct local integration suite and hosted CI provide separate transport evidence; neither substitutes for a compatible agent dynamically discovering the installed skill or pairing as an MCP client.

## Automated catalog discovery without a model turn (2026-12-26)

Evidence revision: `e177342b92f182262325e47ffbf227d8a254ab87`. The installed
Codex CLI 0.180.0 generated its own app-server JSON schema. All six validated
ZIPs were extracted into `.agents/skills` of an owned temporary Git fixture;
a second independently initialized empty Git checkout was the negative control.
The stdio app-server ran with an empty disposable `CODEX_HOME`, `HOME` and
`XDG_CONFIG_HOME`, with no original account configuration or credentials supplied.
Only the initialize handshake and `skills/list` requests ran; no thread or model
turn was created.

After `initialize` and `initialized`, the request was:

```json
{"id":2,"method":"skills/list","params":{"cwds":["<positive-fixture>","<empty-fixture>"],"forceReload":true}}
```

Actual responses: six expected enabled entries with `scope: repo` and exact
extracted `SKILL.md` paths in the positive checkout, zero matching entries in
the empty checkout, and zero per-checkout errors. After removing only the owned
`bridge-testing` package and repeating the same request with forced refresh,
five expected entries remained, the removed name was absent, and the empty
checkout still had zero entries/errors. No global catalog was modified.

| Source-matched ZIP | SHA-256 |
| --- | --- |
| anything-bridge | `305f32ecc1db07d949b9dc6e12fae9f33a8519faddb8be14c2f752e3d9d84b4e` |
| bridge-runtime | `3604eaeabbeafe5393758bf4b7195a3298a0c91c8638ca804a300a082de174ec` |
| bridge-security | `da0ed4cb42cb00ffa12c90e8b93c36c7cd702df02bb677028e0c2eba8417f43f` |
| bridge-testing | `18b039d388a32edfd3b71599bb8ceb2693124f795cbdb2c2968aad0143e4f209` |
| cli-discovery | `6d77a00d89ee950b84351a8ccfbdc3c3e2c512a282e727ab258591cdf670afc5` |
| mcp-generator | `1af097f6ab5f10cd7caaa6199d565019fb939c253fc67b29d794aa70fb307e7f` |

The catalog discovery check demonstrates all six local packages as discoverable
by this exact host, including a cache-invalidation control. It does not establish
implicit model selection, native MCP pairing, or actual HTTP transport.

## Remaining acceptance

Implicit model selection and activation, actual HTTP/MCP invocation from an authorized agent host with the required loopback permission, and clean target-host installation/removal remain open. Do not request broader privileges merely because the host denied the socket. Repeat the scoped fixture only through an explicitly authorized compatible test environment. The [portable packaging contract](../.github/packaging.md) and [acceptance matrix](acceptance-matrix.md) describe separate source and package evidence.
