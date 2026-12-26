# Roadmap and evidence

[Roadmap #2](https://github.com/ginmp8/anything-bridge/issues/2) tracks issues #3–#28.
Current pinned results and their limits are in the
[acceptance evidence matrix](acceptance-matrix.md). Every roadmap row has
outstanding work; no row certifies a release or closes an issue.

## Reproduce the checks

The [acceptance evidence matrix](acceptance-matrix.md) links current pinned
receipts and distinguishes hosted source checks, downloaded package consumers,
local runs, fixtures and real runtime probes. The
[workflow](../.github/workflows/build.yml) runs the
[test program](../tests/AnythingBridge.Tests/Program.cs) on windows-latest,
ubuntu-latest and macos-latest. Run these commands from the root with .NET 10.

```sh
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

Expect exit zero and a check count. Record any skipped symlink check.
The suite uses temporary files, a child process and loopback sockets.
It requires no GitHub login. The [Windows quickstart](windows-quickstart.md)
reports a separate development-machine smoke test. CI does not establish
live account access, agent-host compatibility or clean-machine acceptance.

## Issue matrix

Source names refer to [the CLI project](../src/AnythingBridge.Cli/).
The evidence column describes checks in the test program unless explicitly
identified as a document or source inspection.

| Issue | Feature or source | Available evidence | What remains |
| --- | --- | --- | --- |
| #3 | Foundation | Both Build runs above | Review and integration of the foundation |
| #4 | GhDiscovery | PATH limits, non-executable files on Unix, fingerprint changes | Filesystem race between verification and start |
| #5 | Registry | Concurrent saves and v1 read with v2 export | Multi-process recovery and lifecycle validation |
| #6 | RepositoryMetadataPolicy and HttpClientGrants | Client, repository and executable scope, revocation before dispatch, expired HTTP client | Operator grant management and pairing |
| #7 | GhCommandInspector and GhHelpInventory | Bounded nested built-in help inventory, typed syntax fixtures, provenance, drift checks, review-only authority, disposable isolated config; [real gh help probe](command-schema-inventory.md#real-github-cli-help-probe) covers gh 2.108.0 on Debian | Additional versions/platforms, inventory truncation and manual review of ambiguous syntax; aliases and extensions remain excluded |
| #8 | Fixed GH, .NET, Git and help runners | Structured arguments and scoped environments, bounded wait on cancellation or output fault even with uncooperative pipes, live-leader process-tree cleanup | Strong containment after leader exit across platforms and remaining isolation/resource-limit evidence |
| #9 | TrustedGhProfile and repo-view | Account mismatch denied, lookalike response host rejected | Repeat authorized live read with recorded versions |
| #10 | ScopedStdio | SDK client lists one tool, rejects scope change and dispatches once | Independent client acceptance on a clean installation |
| #11 | ScopedHttp | Missing or wrong token returns 401, wrong Host or browser Origin returns 403, two clients tested independently | Full live Streamable HTTP interoperability and pairing |
| #12 | Windows interoperability | Development smoke report in quickstart only for live use | Clean Windows setup, redacted client transcripts and removal evidence |
| #13 | [Command schema inventory](command-schema-inventory.md) | Passive explicit and approved PATH detection, consent-gated pinned help capture (including the standard Git usage exit), nested typed schemas with corrections, reviewed versioned schema registry lifecycle with atomic concurrent writes, version/identity drift checks, and real dotnet registration | Hosted Windows and macOS execution receipts |
| #14 | [Operational Skill](../skills/anything-bridge/SKILL.md) | Six standalone skills and independent archive consumer; [native Codex workflow evidence](skill-host-acceptance.md) verifies explicit skill reads, six-skill native catalog discovery with negative/refresh controls, offline success/denial and missing-runtime stop | Implicit skill selection/activation, permitted agent-host HTTP/MCP pairing and clean installation/removal; loopback was denied in the attempted native host |
| #15 | CLI to MCP | Reviewed `git rev-list` schema maps to the existing typed Git probe; real Debian CLI + official SDK stdio test covers exact scope, pin/resource checks, invalid inputs, unsupported commands, no grant and revoke | Hosted Windows and macOS execution receipts; external client pairing |
| #16 | [Read-only desktop notification adapter](notification-adapter.md) | Pinned Debian `xfce4-notifyd` 0.9.7-2; live isolated D-Bus/Xvfb checks for server information and capabilities; strict manifest, revocation, parser, bus-route, and argument denials | Compatibility with other daemon versions; executable fingerprint and process-start race remains |
| #17 | English documentation | [Architecture](architecture.md), [threat model](threat-model.md), quickstart and [license](../LICENSE) | Contributor and security policies, support, authoring, attribution and release notes |
| #18 | Gateway | HTTP credentials share a single launch scope | Multi-integration routing and isolation |
| #19 | [Reviewed local OpenAPI GET](reviewed-openapi.md) | Strict OpenAPI 3.0/3.1 subset, source-hash-bound versioned contract, explicit response-field allowlist, separate expiring/revocable grant, and local TCP fixture coverage for CLI plus official MCP SDK stdio | No TLS, external origins, auth, headers, references, arrays, or nested schemas; hosted Windows and macOS execution receipts |
| #20 | Application Skill generation | No generator or generated artifact in this tree | Versioned contract, deterministic generation, diff review, validation and authorized agent interaction |
| #21 | Local Git MCP | Pinned local HEAD, staged-index boolean, unchanged five-ID `rev-list` operation, and the separately granted `git_recent_first_parent_metadata` operation; inert real Git tests compare timestamps and actual merge parents and confirm first-parent traversal; exact catalog kind, generation and fixed argv | Full status remains held because local filters, fsmonitor and attributes may execute; detailed history beyond the bounded metadata and host/client receipts remain outstanding |
| #22 | .NET CLI | Bounded SDK inventory from supplied output; separate opt-in `dotnet_sdk_version` uses only fixed `--version`, a pinned standard Windows or Debian/Linux host, and a trusted system-host working directory with guarded `global.json` ancestry; inventory schema and grant remain independent | Exact-revision locked Release acceptance plus Windows/Linux execution receipts and client-compatibility review; explicitly granted, isolated project build/test operations and failure/cancellation evidence remain outstanding |
| #24 | Security tests | Scope, pin, token and origin denials | Broader adversarial and resource-bound coverage |
| #25 | [Reviewed MCP reference proxy](reviewed-mcp-reference.md) | Source and official SDK fixture tests define import, separate per-client grant, stdio list/call, structured-result validation, revocation and drift/denial paths; this worktree did not execute them | Process authentication, same-identity loopback impersonation protection, external client pairing and host execution receipts |
| #27 | Runtime recovery | Concurrent registry writes and running-server revocation | Crash recovery and sustained concurrency tests |
| #28 | Distribution | Self-contained packages, archive checksums, unsigned build metadata and a dependency inventory from the published runtime manifest | Signed attestations, dependency auditing, releases, clean install and uninstall checks |

## Parked capabilities

The remaining operation below is deferred. Issue #26 provides planning only; it does not grant authority or execute an external tool.

| Issue | Deferred feature | Evidence needed before activation |
| --- | --- | --- |
| #23 | Docker and Azure CLI | [Passive fixed-shape classification](docker-azure-command-classification.md) available; live opt-in adapters with tested dispatch and side-effect controls remain deferred |
| #26 | [Read-only capability planning](capability-planning.md) | Deterministic selection/refusal against reviewed scoped catalog; grant evaluation and execution remain deferred |

The reference projects listed in the issue have not yet been comprehensively
reviewed for source, licenses, dependencies and security boundaries; no
implementation has been copied from them.
