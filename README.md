# Anything Bridge

Anything Bridge aims to help agents discover and reuse software integrations.
This repository is an early prototype, **not a production-ready bridge**.

## What works today

With the .NET 10 SDK installed:

```text
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore
dotnet run --project src/AnythingBridge.Cli --no-build -- discover gh
dotnet run --project src/AnythingBridge.Cli --no-build -- register gh
dotnet run --project src/AnythingBridge.Cli --no-build -- list
dotnet run --project tests/AnythingBridge.Tests
```

`discover gh` searches a bounded number of absolute directories on `PATH` for
`gh` (`gh.exe` on Windows) and returns its resolved path and SHA-256 fingerprint
as JSON. It reads but does not run the executable. Discovery ignores relative
and inaccessible PATH entries and skips empty, oversized, or non-executable
files. `register gh` saves that metadata; `list` reads it back. The registry is
`AnythingBridge/registry.json` under the current user's .NET LocalApplicationData
directory. Registration replaces the previous `gh` entry. Exit codes are 0
for success, 1 for an operational error, and 2 for unsupported syntax. `--help`
prints the supported syntax.

The fingerprint is untrusted inventory metadata, not publisher trust or an
authorization grant. The registry is untrusted local data and registration
**does not authorize execution**. Dispatch rechecks the executable fingerprint
before starting it, with a remaining filesystem race between that check and
process start. Protect the registry directory with normal OS user permissions.

The source now includes one narrowly scoped API operation,
`github.repository.metadata`, backed by the fixed read-only `gh repo view`
command. It validates a client ID and exact owner/repository pair, requires an
explicit client/repository/executable grant, and rechecks that grant at
dispatch. Grants are in-memory only and are lost on process restart, which
returns access to deny-by-default. The current CLI does not expose grant
management or this operation, and no MCP transport is provided.

## Not implemented

There is no command-tree discovery, version checking, durable grant storage,
grant-management CLI, MCP server or client, or end-to-end real-backend evidence.
Only the fixed repository metadata operation is implemented; other commands
and write operations are unavailable. This prototype does not yet satisfy the
initial vertical-slice acceptance criteria. Do not use it as a production
security boundary. See [the threat model](docs/threat-model.md) and
[roadmap](docs/roadmap.md).

Licensed under the [MIT License](LICENSE).
