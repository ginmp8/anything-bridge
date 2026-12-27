# Generate a reviewed MCP tool and serve it over stdio (#15/#10)

The generator supports two fixed inventory operations and one typed Git
adapter selected from the reviewed schema registry. It does not transpile,
regenerate, install, or grant authority to an arbitrary CLI.

```text
anything generate mcp gh
anything generate mcp dotnet
anything generate mcp git-metadata
anything generate mcp git <absolute-schema-registry-file> <schema-id>
```

The output is versioned inventory-only JSON with the canonical tool name,
description, annotations, closed MCP input schema, fixed adapter argv
mapping, and structured result/error contract. It is a passive contract,
not an executable manifest or an authorization grant. The server rebuilds
the matching canonical typed descriptor from code; it does not read a
generated file and turn it into commands.

| Generator | MCP tool | Adapter |
| --- | --- | --- |
| `gh` | `github_repository_metadata` | Fixed `gh repo view github.com/<owner>/<repo> --json name,description,url,visibility,isPrivate,defaultBranchRef`; the executable, account and repository are exact operator-selected pins. |
| `dotnet` | `dotnet_sdk_inventory` | Fixed `dotnet --list-sdks`, from the pinned standard Windows or Debian/Linux host (`/usr/share/dotnet/dotnet` on Linux). |
| `dotnet-version` | `dotnet_sdk_version` | Fixed `dotnet --version`, from the separately registered standard host, with the working directory fixed to its trusted system directory and `global.json` absent throughout that directory's ancestor chain. |
| `git-metadata` | `git_recent_first_parent_metadata` | Separate typed operation runs fixed `git -C <pinned-root> --no-pager --no-optional-locks rev-list --timestamp --parents --first-parent --max-count=5 HEAD --` with the standard Git host. |

Git's `--timestamp --parents` text record order is timestamp, commit object
ID, then zero or more parent object IDs. The structured metadata operation
labels these as `committerTimestamp`, `commitObjectId`, and
`parentObjectIds`. It returns at most five records containing the timestamp
in Unix seconds and the actual parent object IDs in Git's output order.
`--first-parent` controls which
commits are traversed; with `--parents`, merge records still contain every
actual parent. It does not return author or message data, tree or file
contents, diffs, status, or worktree information. Its catalog kind,
generation, and client grant are separate from the ID-only operation.
| `git` plus a reviewed registry record for `rev-list` | `git_recent_first_parent_commits` | Existing typed `GitHeadProbe` adapter runs fixed `git -C <pinned-root> --no-pager --no-optional-locks rev-list --first-parent --max-count=5 HEAD --` with the standard Git host. |

The scoped generated .NET adapter accepts only the reviewed standard host for
the current Windows or Debian/Linux platform. Unsupported platforms fail
before process start. The `dotnet` operation remains the fixed `--list-sdks` inventory. `dotnet-version` is a distinct opt-in contract, catalog kind, generation, and grant. Its closed output contains `version`, `executableSha256`, and `sdkVersion`; it reports the SDK selected by the pinned host from the trusted system directory and does not claim project-effective resolution.

All generated operations take **no caller arguments**. Nested flags like `repo`
or `owner`, unexpected properties, arbitrary command names, unsupported
CLIs, and resource/argv overrides are not part of the contract. Fixed
nested CLI command and flags are wired into the typed adapter; no shell,
arbitrary execution or discovered-but-unreviewed command is accepted.

### Generate the reviewed Git adapter

Create a version 1 inventory schema with the existing #13 path, register it
as reviewed, then name that registry record when generating the MCP contract.
Git's standard `rev-list -h` prints usage and exits 129; the help capture path
accepts that status only when the pinned standard Git host prints the matching
`usage: git rev-list` prefix. Other nonzero help captures remain failures.

```text
anything command-schema detect --executable /usr/bin/git
anything command-schema capture-help /usr/bin/git <git-sha256> <new-capture-file> --confirm-code-execution -- rev-list -h
anything command-schema create <new-schema-file> <capture-file>
anything command-schema registry register <absolute-schema-registry-file> git-rev-list <schema-file> --reviewed
anything generate mcp git <absolute-schema-registry-file> git-rev-list
anything gateway-catalog register-git <absolute-catalog-file> git-fixture <absolute-schema-registry-file> git-rev-list <absolute-repository-root> --confirm
anything gateway-catalog enable <absolute-catalog-file> git-fixture --confirm
```

The converter accepts only the `git rev-list` path from a reviewed schema for
the platform's standard Git host (`/usr/bin/git` on Linux, standard Git for
Windows on Windows). It emits a closed empty input schema because the typed
adapter fixes `HEAD`, first-parent traversal, and the five-commit limit. The
contract includes registry/schema versions, reviewed time, schema hash,
command path, and executable hash. Unsupported registry paths such as
`git status` do not produce executable MCP contracts. Registration derives
the executable path and hash from that reviewed record, checks the live pin,
and validates one normal local repository root. Linux rejects special Git metadata
files (including FIFOs) and opens HEAD/config without following links or
blocking on a FIFO. The Linux adapter is limited to x64 and arm64 systems with
statx support. The generated MCP tool cannot select a Git path, resource,
revision, or flag.

## Bind a particular local client

Follow [scoped gateway catalog and grant binding](scoped-gateway-catalog.md)
to register the intended typed integration with its actual pin, explicitly
enable it, and configure a separate versioned local grant file with that
integration's ID, generation and scope fingerprint. Use two distinct
absolute local paths in protected directories. Registration and generation
do not grant access. A valid grant may contain zero scopes.

Configure a trusted local MCP launcher to set a **process-only** environment
variable `ANYTHING_BRIDGE_STDIO_TOKEN` to that client's own 32-byte
random bearer credential represented as 64 hex characters. Store only its
digest in the explicit scoped grant file. Do not type the bearer into
argv, expose it in configuration screenshots, print it, persist it in
generated files, or use a legacy HTTP token as a fallback. Use the trusted
launcher's protected secret environment configuration rather than a shell
command embedding it.

Configure the launcher to run this command (replace the placeholders, but
never put the token on the command line):

```text
anything serve-stdio-generated <gh|dotnet|dotnet-version|git|git-metadata> <integration-id> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm
```

The launcher starts one local SDK stdio process. The CLI consumes its
credential into a request-authority digest, clears the environment variable
before server and adapter execution, and does not print the credential.
Before the MCP SDK parses input, generated stdio accepts at most 64 KiB per
raw LF-delimited JSON-RPC frame, using the same bounded input stream as the
reviewed OpenAPI and reference servers. This covers the SDK initialize,
tools/list, and tools/call exchanges for the generated contracts: every
generated tool has a closed empty input schema, so callers cannot supply large
tool arguments. Oversized frames terminate input before parsing; later frames
are not processed. This transport bound does not change catalog or grant
semantics.
The same generated descriptor is exposed only while the chosen exact
catalog scope is enabled and bound to that digest. An authenticated client
without the exact binding receives no listed tool and cannot invoke it.
The server has no global/static tool collection. It reloads the current
catalog/grant binding for discovery and checks it again immediately before
typed adapter dispatch; an operator may revoke the scope or remove the
credential without restarting a still-connected process. A call cannot
choose an integration ID, executable path, repo, directory or flags.
A denied call yields a generic MCP error and does not launch an adapter.
There is one immediate backend admission slot, with no queue.

The separate `serve-dotnet-sdk-inventory` entry point retains operator confirmation and
accepts only the standard host's SHA-256 pin; it does not accept a
caller-selected host, environment, invocation, or project. Linux hashing uses
the existing regular-file helper, which rejects symbolic links and opens the
host with no-follow semantics on Linux x64 and arm64. The Linux installation path is fixed at
`/usr/share/dotnet/dotnet`; `/usr/bin/dotnet` aliases are not accepted.

The production adapters independently verify the exact executable identity
and scope and use their existing fixed, scrubbed process start contract,
bounded capture, cancellation and timeout. Stdout is reserved for SDK
protocol messages. Stderr and tool errors do not echo raw local command
output or the bearer. The original `serve-stdio` and scoped HTTP endpoint
remain unchanged: the new reviewed Git kind is stdio-only and excluded from HTTP
listing and dispatch even if the client has a matching grant. Existing gh, dotnet, and Git output contracts remain
version 1; `GitHeadProbe` now also supports the pinned standard Linux Git host.

## Verification and remaining boundaries

Use the exact-revision Release suite:

```text
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

Run the focused real Git + SDK stdio fixture with:

```text
dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --reviewed-mcp-tests-only
```

The generated stdio fixtures launch real independent official C# MCP SDK
clients over a child's stdio. The GitHub typed-adapter fixture verifies its
actual fixed pinned process invocation and synthetic profile, substituting
only an inert local metadata-producing subprocess at the start seam; it
uses no live account. The reviewed Git fixture creates one local commit in a
temporary repository, pins `/usr/bin/git`, then calls the production CLI over
stdio through the official SDK client. It uses no remote, account, or
credentials. The focused .NET SDK test exercises the actual generated
production stdio CLI with the standard Windows or Debian/Linux host through
the bounded runner and an independent official C# MCP SDK client. It checks
missing, malformed and wrong pins, denied grants, fixed tool discovery and
arguments, a successful inventory, executable drift, malformed and oversized
output, and cancellation. Other platforms are not
claimed as supported. The tests exercise the exact closed contract and
scope/authorization negatives, including a grant change between list and
call; consult exact CI results before claiming execution/pass.

This demo maps three explicitly reviewed fixed operations, not arbitrary CLIs
or dynamically generated command execution. The local launcher remains a
trusted actor and must not proxy stdio outside the local machine. Process
environment and memory are not a tamper-proof secret store; the environment
variable is cleared but erasure of immutable managed strings is not
guaranteed. Grant and catalog files are independently validated snapshots;
a revocation observed before dispatch denies the call, but a file
replacement during subsequent adapter preflight or in-flight execution is
not an atomic revocation/OS-start boundary. External client pairing, live
authenticated gh, broader CLI coverage and clean Windows acceptance remain
separate. No merge, release, or completion of #15/#10 is claimed by merely
generating a schema.

For the metadata operation, shallow repositories and local graft metadata are rejected before launch; this prevents known parent-list rewriting. The existing same-user filesystem replacement race remains.
