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

## Remaining acceptance

Native automatic skill discovery, actual HTTP/MCP invocation from an authorized agent host with the required loopback permission, and clean target-host installation/removal remain open. Do not request broader privileges merely because the host denied the socket. Repeat the scoped fixture only through an explicitly authorized compatible test environment. The [portable packaging contract](../.github/packaging.md) and [acceptance matrix](acceptance-matrix.md) describe separate source and package evidence.
