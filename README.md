# Anything Bridge

Anything Bridge aims to help agents discover and reuse software integrations.
This repository is an early prototype, **not a production-ready bridge**.

`anything --version` reports the unreleased build identity as JSON. Official workflow packages embed and verify their exact build commit; local unpinned builds report `null` rather than claiming a release.

## What works today

Start with the [credential-free fixture checks](docs/roadmap.md#reproduce-the-checks).
The [roadmap issue matrix](docs/roadmap.md#issue-matrix) tracks feature work;
the [acceptance evidence matrix](docs/acceptance-matrix.md) records pinned
hosted, local, fixture and runtime results; see [unreleased implementation notes](docs/unreleased.md) for recent changes and remaining acceptance gaps. The
[portable Skill](skills/anything-bridge/SKILL.md) covers one fixed GitHub
operation. For an authorized live read, follow the
[Windows quickstart](docs/windows-quickstart.md). Its development smoke report
does not establish clean-machine acceptance.

The following .NET 10 examples are separate actions. Get explicit operator
approval before replacing inventory, executing inspection or reading a live
repository. Supply trusted local values for placeholders.

```text
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore
dotnet run --project src/AnythingBridge.Cli --no-build -- discover gh
dotnet run --project src/AnythingBridge.Cli --no-build -- register gh
dotnet run --project src/AnythingBridge.Cli --no-build -- list
dotnet run --project src/AnythingBridge.Cli --no-build -- inspect-gh "<sha256>" --confirm
dotnet run --project src/AnythingBridge.Cli --no-build -- repo-view "<sha256>" "<account>" "<owner>" "<repository>" --confirm
dotnet run --project tests/AnythingBridge.Tests
```

`discover gh` searches at most 128 absolute directories on `PATH` for `gh`
(`gh.exe` on Windows) and returns its physically resolved path and SHA-256
fingerprint as JSON. It reads but does not run the executable. Discovery
ignores relative and inaccessible PATH entries, Windows network/device paths,
paths with more than 256 components, and files that are empty, larger than
128 MiB, or non-executable. Each discovery or pinned inspection has a
cooperative 10-second deadline; asynchronous hashing observes cancellation and
stops if the file grows beyond its initial bounded size. Symlink and junction
components are resolved before inventory and later identity checks; an
unresolvable or cyclic link is skipped. Synchronous filesystem metadata calls
can still stall beyond the cooperative deadline. `register gh` saves that
metadata; `list` reads it back. The registry is
`AnythingBridge/registry.json` under the current user's .NET LocalApplicationData
directory. Registration replaces the previous `gh` entry. Exit codes are 0
for success, 1 for an operational error, and 2 for unsupported syntax. `--help`
prints the supported syntax.

Use `manifest export` to print the versioned inventory JSON, and
`manifest import <file> --confirm` to replace inventory from a validated file.
`unregister gh --confirm` clears the inventory. `manifest restore --confirm`
restores the last valid backup, even if the current catalog is corrupt,
normalizing it to version 2 with restore provenance. Use the explicit
`manifest restore-exact --confirm` mode to reinstall the previously promoted,
validated backup byte for byte without rewriting the backup. Version 1 catalogs
remain readable; exports and ordinary writes use version 2. Exact restore
preserves the original version, formatting and provenance, including ignored
legacy v1 metadata; subsequent export still normalizes v1 to inventory-only.
Both format versions require strict, bounded JSON with exact property names
and no unknown or duplicate properties. Mutations are serialized by the local
cooperative lock, stage and flush before atomically promoting, and normal
writes refuse to overwrite invalid data. The manifest carries no grants.
See [manifest validation and recovery](docs/registry-manifests.md) for commands,
compatibility, recovery checks and limitations.

The fingerprint is untrusted inventory metadata, not publisher trust or an
authorization grant. The registry is untrusted local data and registration
**does not authorize execution**. Dispatch rechecks the executable fingerprint
before starting it. The repository metadata backend repeats the profile and
fingerprint checks with a cooperative 10-second final validation budget,
then checks cancellation and that budget in the grant-locked dispatch callback
before invoking the process starter. The final path-based check and launch are
not atomic; file, directory and profile changes can still race the OS launch.
Protect the registry directory with normal OS user permissions. See the
[threat model](docs/threat-model.md) for the residual boundaries.

`inspect-gh` requires the local operator to supply the registered SHA-256 and
`--confirm`. It runs `gh version`, root help, then nested `--help` for commands
listed in recognized built-in sections. It prioritizes `repo` and `repo view`
when their parent help lists them, preserving the existing metadata inventory
within the traversal budget. It skips aliases, extensions, plugins,
and children under unknown syntax. Each process gets a cleared credential
environment and a fresh executable fingerprint check. Inspection stops after
60 seconds, 128 inventory entries, or command depth 8; each process has a
10-second timeout and 64 Ki-character cap per output stream. Drift or cancellation discards partial
inventory. Schema version 3 records executable path, SHA-256, capture time, gh
version output, typed command/argument/flag metadata, and review diagnostics.
Unrecognized or unstructured syntax stays marked for review. `grantsExecution`
is always false. A Debian run against installed `gh` 2.108.0 (2026-12-16),
using a disposable inventory and the explicit fingerprint confirmation,
returned 128 entries, including `repo view`, with review diagnostics and no
registry mutation or execution grant. This demonstrates the bounded inspection
on that host, not compatibility with every gh release, locale, or platform.

When full inspection reaches 128 entries, inspect one reviewed built-in root
with `inspect-gh-tree <registered-gh-sha256> <root> --confirm`. The root must
be one strict command token listed exactly once in a complete recognized
built-in root help section. The review contains only that root and recognized
descendants, with `selectedRoot` and `scope: "selected-root-subtree"`; it makes
no claim about other roots. Alias, extension, plugin, unknown, ambiguous, and
unlisted roots fail closed before requested child help. The command keeps the
same pin, isolation, timeout, depth, entry, and output bounds. Its review grants
no execution authority.
On Debian with gh 2.108.0, the independently hash-pinned `repo` probe captured
30 entries, including `repo view` and nested repository subcommands. It made
no API requests or grants. The root parent is intentionally outside the returned
subtree, so the ordinary parent-not-captured review diagnostic can be present.

## Generic CLI discovery and inventory-only schemas (#13)

`command-schema detect` fingerprints an explicit executable path or candidate
files from explicitly approved PATH directories without launching them.
Live help and version capture require the current SHA-256 and
`--confirm-code-execution`; nested help is captured one operator-approved
command at a time. Unknown CLIs can be described from offline help captures
with reviewed type corrections. The resulting versioned schema is inventory
only and has no command executor. See
[command schema inventory](docs/command-schema-inventory.md) for bounds,
provenance, stale checks, and reproducible dotnet examples. Reviewed schemas
can be intentionally registered at an explicit file path with stable IDs;
registry discovery grants no authority and never launches commands.

`anything inventory dotnet-packages < capture.json` validates a supplied
package-list capture offline; it starts no `dotnet` process and makes no
network request.
Only v1 JSON captured with the exact `--include-transitive` parameter is
supported ([official .NET package-list reference](https://learn.microsoft.com/dotnet/core/tools/dotnet-package-list)).
The fixture is a captured shape with its project path redacted to a neutral
synthetic label. It is capture-only: omitted arrays, provenance, and filtered
results are not claimed or inferred.

The source now includes one narrowly scoped API operation,
`github.repository.metadata`, backed by the fixed read-only `gh repo view`
command. It validates a client ID and exact owner/repository pair, requires an
explicit client/repository/executable grant, and rechecks that grant at
dispatch. Grants are in-memory only and are lost on process restart, which
returns access to deny-by-default. The local `repo-view` action is a one-shot
operator workflow that requires `--confirm`, the registered executable hash,
the expected active GitHub.com account, and the exact validated owner and
repository. It selects the operator-controlled platform profile: on Unix,
absolute `XDG_CONFIG_HOME/gh` when set or `HOME/.config/gh`; on Windows,
`ApplicationData/GitHub CLI` (the existing Windows policy, even if XDG is set).
Relative or missing roots are rejected. This is a deliberate trusted-profile
policy, not full emulation of [gh environment precedence](https://cli.github.com/manual/gh_help_environment):
inherited `GH_CONFIG_DIR` is ignored. The active account is verified, then
`GH_CONFIG_DIR` is pinned to that profile after clearing inherited
environment variables. The request pins `github.com`, and returned URLs must
be HTTPS GitHub.com URLs for the exact requested repository. Stdout contains
only structured results; child stderr and process details are discarded, and
the ephemeral grant is revoked in a `finally` block. The metadata preflight
passes request cancellation through registry, executable and profile reads.
No live account was used
for fixture validation.

## Passive Docker/Azure operation classification (#23)

`command-schema classify <docker|az> <command-shape...>` reviews exact literal
argv shapes without launching the named CLI. It distinguishes recognized
read-only shapes from denied write, destructive, privileged and credential-sensitive
shapes, rejects unknown or malformed input, and grants no execution. See the
[Docker/Azure classification guide](docs/docker-azure-command-classification.md).
Live CLI validation and scoped adapters remain outstanding.

## Read-only desktop notification adapter (#16)

Anything Bridge includes a reviewed Linux adapter for Debian
`xfce4-notifyd` 0.9.7-2. It pins `/usr/bin/gdbus` in a versioned manifest and
exposes only server information and capability reads over a validated local
session bus. The manifest can be explicitly revoked; the adapter does not send,
close, or inspect notification history. See the
[notification adapter guide](docs/notification-adapter.md) for the command
contract, bus policy, process bounds, real isolated daemon fixture, and
deterministic portable notification Skill generator.

## Local MCP over stdio

A trusted local MCP host can launch the server with a single explicit scope:

    anything serve-stdio <registered-gh-sha256> <account> <owner> <repository> --confirm

Use the built executable in place of `anything`. The server only offers
`github_repository_metadata`; there are no tool arguments and the scope cannot
be changed over MCP. The pinned registry entry, executable, and configured local
GitHub.com account are checked at dispatch. The local launcher is the authority:
stdio does not authenticate a remote client and must not be exposed as a network
service. The server allows one backend call at a time and returns a tool error
when busy. On Windows, a separate client successfully listed the single tool,
rejected request-time repository changes, and retrieved public metadata from
`ginmp8/anything-bridge` using the installed GitHub CLI. The automated suite uses
a fixture and does not need credentials.

## Generate a reviewed MCP tool and run it over local stdio

```text
anything generate mcp gh
anything generate mcp dotnet
anything generate mcp git <absolute-schema-registry-file> <schema-id>
anything serve-stdio-generated <gh|dotnet|git> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm
```

Generation returns a versioned inventory-only schema for the reviewed
GitHub repository metadata, standard Windows or Debian/Linux .NET SDK inventory, or reviewed
Git first-parent history adapter (standard Git on Linux and Windows).
It does not run a CLI, select an executable, store a credential or grant
permission. To serve it, the trusted local launcher uses an enabled entry in
the separate scoped catalog, an exact client grant, and passes its own secret
only through the protected child-process environment variable
`ANYTHING_BRIDGE_STDIO_TOKEN`. The server consumes and clears that variable
before dispatch and checks the current binding for discovery and every call.
The generated tool has a closed argument-free schema; all executable paths,
repository/account and command arguments remain operator-owned.

See [generated MCP over stdio](docs/generated-mcp-stdio.md) for the contracts,
setup, version/platform boundaries, reproducible checks and limitations.
This optional mode does not change the older `serve-stdio` or other MCP
entry points.

## Reviewed local MCP reference adapter

Issue #25 also supports one explicitly imported, closed-scalar tool from a
trusted local `127.0.0.1` MCP reference endpoint. Import stays non-authorizing;
a separate owner-private, expiring grant binds one client credential to the
exact manifest bytes, tool and schema. The local stdio adapter rechecks the
grant and the reference identity/schema before each call, returns only a
validated structured result and does not forward the grant credential, ambient
credentials or remote text.
The reference server self-reports its identity, so same-identity loopback
impersonation is not prevented. See the [reviewed MCP reference guide](docs/reviewed-mcp-reference.md)
for commands, limits and the trust boundary.

## Single-client MCP over loopback HTTP

An operator can configure an independent machine-generated token of 32 random
bytes (64 hex characters) through the server process environment variable
`ANYTHING_BRIDGE_HTTP_TOKEN`. Keep the value out of command lines, source control
and logs. Then launch:

    anything serve-http <port> <registered-gh-sha256> <account> <owner> <repository> --confirm

The only route is `http://127.0.0.1:<port>/mcp`. Set the client Authorization
header to the Bearer token for every request. Use the numeric address, not an
alias. The server denies other Hosts, browser Origin headers, and absent or
incorrect credentials. It is stateless, serves one exact repository, and
contains no remote pairing or durable per-client grants. Share the token with
only one trusted local client; stop the server and replace the token to revoke
access. Do not expose or proxy this endpoint outside the machine.

A Windows smoke test negotiated MCP, listed the single tool, verified the denial
cases, and fetched real public GitHub metadata. The automated suite runs
credential-free denial checks. Interactive pairing and live checks on other
platforms are not covered.

### Optional execution receipts

HTTP receipts are opt-in. Existing unkeyed requests retain their behavior. To
initialize a protected local journal, use
`anything init-http-receipts <absolute-directory> --confirm` and set
`ANYTHING_BRIDGE_HTTP_RECEIPT_DIRECTORY` before starting `serve-http`.
Clients that need receipt protection supply the explicit
`Anything-Bridge-Operation-Id` header; see the
[execution receipt contract, capacity, and limitations](docs/execution-receipts.md).
The server does not automatically initialize, reset, or replay journal state.

## Scoped integration catalog and local multi-integration gateway

The [separate scoped catalog and grant binding](docs/scoped-gateway-catalog.md)
provides local operator registration, list, enable/disable and removal of
known pinned read-only integrations. Registration starts disabled and is
inventory only. To opt in to the independent local multi-integration endpoint,
provision exact per-client bindings in a separate protected grant file, then run:

```text
anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm
```

The endpoint exposes and calls only the enabled, exactly bound typed adapters
for each bearer. Registration or discovery alone does not authorize a call.
The legacy registry, single-tool HTTP endpoint and its grants remain unchanged.

## Separate local HTTP client grants

Alternatively, set `ANYTHING_BRIDGE_HTTP_USE_GRANTS=1` and omit
`ANYTHING_BRIDGE_HTTP_TOKEN`. In the same OS-user-protected directory as the
registry, create `http-clients.json` as a separate operator-owned configuration.
It is not imported or restored by inventory commands. Format:

```json
{"version":1,"clients":[
  {"id":"local-client-a","tokenDigest":"<64 hex characters>","expiresUtc":"2026-12-31T12:00:00Z"}
]}
```

Generate an independent random 32-byte token per client; store only its SHA-256
digest as hex in the file. Hash the 32 **decoded** bytes, not the text form.
Provision each client with its own raw token outside of logs or command lines.
All clients are restricted to the same repository selected at server launch.
Atomically replace the file to add or remove a client. The server rereads it
on requests and again before tool execution; removal blocks new dispatch, not a
backend operation already in flight. An absent, malformed, oversized, or
ambiguous file denies access. This is operator-managed provisioning, not an
interactive pairing protocol, and bearer tokens must be kept private.


The Release suite includes two independent official MCP C# SDK Streamable HTTP
clients (v2.4.1) against the real loopback server with synthetic operator grants
and an inert metadata backend. It exercises negotiation, the exact existing tool
contract, calls and concurrent admission, and a real grant-file replacement with
HTTP denial of the revoked client while the other remains authorized. This is
SDK transport interoperability evidence, not a live authenticated GitHub CLI
call, third-party client pairing, stateful session recovery, or different
repository/integration grants per client.

### Managed grants on Windows

For an owner-only grant store managed by the CLI, set
`ANYTHING_BRIDGE_HTTP_USE_GRANTS=managed` when launching the server and omit
`ANYTHING_BRIDGE_HTTP_TOKEN`. This mode uses a separate
`%LOCALAPPDATA%\AnythingBridge.HttpGrants` directory and does not import,
replace, or fall back to the manual grant file.

- `anything http-client provision <client-id> <expiry-utc> --confirm` reads a
  single 64-character hex token from a trusted source through redirected stdin.
  Never put the token in arguments, shell history, or logs. Supply a future
  UTC timestamp ending in `Z`, no more than 30 days away.
- `anything http-client revoke <client-id> --confirm` removes one client.
  New dispatch for that client is denied without restarting the server; any
  operation already in flight is not interrupted.

Only the digest is stored. Management requires Windows and verifies that the
directory and files are private to the current user. The server continues to
allow only the repository pinned at startup. This is local token management,
not interactive pairing.

## Reviewed local MCP reference adapter (#25)

The bridge imports one explicitly reviewed tool from a literal IPv4 loopback
Streamable HTTP endpoint as inventory-only metadata. A separate local stdio
adapter can call that tool only after an operator creates a private expiring
per-client grant bound to the exact manifest, tool and schema. It checks the
grant before contact and the identity/schema again on the same SDK session
before each call. The endpoint self-reports its identity, so a malicious
same-identity loopback process is not authenticated. See the [reviewed MCP
reference guide](docs/reviewed-mcp-reference.md) for the full contract and
limitations.

## Read-only capability planning (#26)

See the [capability planning contract](docs/capability-planning.md). Planning never launches an integration or confers authority.

## Not implemented

Command discovery is bounded, review-only, and skips aliases and extensions.
There is no execution of arbitrary discovered commands, interactive HTTP pairing, or caller-selected repository authority. Exact per-client integration bindings are limited to the reviewed scoped gateway. Arbitrary command execution and general-purpose generated adapters are unsupported. The [reviewed Skill generator](docs/reviewed-skill-generator.md) covers specific bounded contracts only. See [parked features](docs/roadmap.md#parked-capabilities).
The GitHub transports expose only the fixed repository metadata operation.
The separate `serve-dotnet-sdk-inventory` command is read-only and supports the standard Windows and Debian/Linux SDK hosts. Project
build/test execution and write operations are unavailable. This prototype does not yet satisfy the
full initial vertical-slice acceptance criteria. Do not use it as a production
security boundary. See [the threat model](docs/threat-model.md) and
[roadmap](docs/roadmap.md).

Licensed under the [MIT License](LICENSE).

### Offline adapter inventories

These commands read only redirected standard input. They do not launch an
executable, contact an API, publish an MCP tool, or grant authority:

```sh
anything inventory openapi < reviewed-openapi.json
anything inventory dotnet-sdks < captured-sdk-list.txt
anything inventory dotnet-runtimes < captured-runtime-list.txt
anything inventory dotnet-packages < captured-packages-v1.json
anything inventory dotnet-trx < reviewed-results.trx
anything inventory git-status < git-status-porcelain-v1-z.bin
anything inventory git-log < git-log-tformat-z.bin
```

The OpenAPI inventory includes only supported GET metadata and always requires
review. The SDK inventory accepts a bounded capture of fixed
`dotnet --list-sdks` output; that inventory command never starts .NET.
The runtime inventory accepts bounded `dotnet --list-runtimes` output with
framework, semantic version, and absolute shared-runtime directory fields; it
also never starts .NET or changes stored state. The capture reflects the invoked
`dotnet` architecture (or its requested architecture on supported versions), not
a machine-wide inventory. See the [official .NET CLI documentation](https://learn.microsoft.com/dotnet/core/tools/dotnet).

The package inventory accepts a bounded version 1 JSON capture produced with
`dotnet package list --include-transitive --format json --output-version 1`.
It consumes decoded text through the host's standard input reader and measures
the resulting string as UTF-8 bytes; it does not validate the original stdin
byte sequence as strict UTF-8.

To opt in, redirect a single TeamTest 2010 TRX report to `dotnet-trx`.
The command never searches for reports or runs tests. It accepts up to 1 MiB
of decoded text measured as UTF-8 and 64 XML levels including the root.
JSON contains only the recognized `ResultSummary` outcome and declared
`Counters`. These values alone cannot prove which tests ran or passed.
Invalid input exits with code 2 and leaves stdout empty.

The passive Git status inventory parses supplied bytes from
`git status --porcelain=v1 -z`; it does not invoke Git or inspect repository
paths. See the [Git status inventory guide](docs/git-status-inventory.md) for
limits, exit codes, and a real capture pipeline.

The passive Git log inventory parses supplied bytes from the exact bounded
`git log --no-color --no-decorate --encoding=UTF-8 -z --format=tformat:%H%x00%P%x00%ct%x00%s` format; it does not invoke Git or
inspect repository paths. See the [Git log inventory guide](docs/git-log-inventory.md)
for timestamp semantics, bounds, and evidence limits.

### Reviewed loopback OpenAPI GET

Roadmap #19 now supports one strict, operator-reviewed OpenAPI GET at a pinned
literal loopback origin. Review writes a source-hash-bound contract and an
explicit response-field allowlist. A separate expiring grant is required by
both the CLI and official MCP SDK stdio tool. See the [supported subset,
commands, and auth limits](docs/reviewed-openapi.md).

### Live .NET SDK inventory over local stdio (Windows and Debian/Linux)

A separate server can list installed SDKs on the reviewed standard host for
Windows or Debian/Linux:

```text
anything serve-dotnet-sdk-inventory <sha256> --confirm
```

Use the SHA-256 of trusted `dotnet.exe` in Windows Program Files or
`/usr/share/dotnet/dotnet` on Debian/Linux. The server does not accept an
installation path from the client or from the command line. The local operator must verify
and pin a trusted install before launching this stdio server for a trusted
client. The single tool, `dotnet_sdk_inventory`, takes no arguments and runs
only the fixed `--list-sdks` operation, without a shell or inherited
credentials. It bounds time and output, checks the host fingerprint on each
invocation, and fails closed if the host changes. It does not expose HTTP,
build or test projects, install dependencies, or provide an isolation boundary
against an already compromised administrator-managed .NET installation.

Run `anything inventory github-metadata-descriptor` to inspect a versioned
description of the fixed GitHub metadata operation. The descriptor documents
internal scope checks, not request-time MCP arguments. It is not a grant.
