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

`discover gh` searches absolute directories on `PATH` for `gh` (`gh.exe` on
Windows) and returns its path and SHA-256 fingerprint as JSON. It reads but
does not run the executable. `register gh` saves that metadata; `list` reads
it back. The registry is `AnythingBridge/registry.json` under the current
user's .NET LocalApplicationData directory. Registration replaces the previous
`gh` entry. Exit codes are 0 for success, 1 for an operational error, and 2
for unsupported syntax. `--help` prints the supported syntax.

The fingerprint is an inventory snapshot, not an authenticity check. The
registry is untrusted local data and registration **does not authorize
execution**. List does not check whether the executable changed. PATH entries
and executable files must be trusted by the local user; discovery may read
files and follows filesystem links. Protect the registry directory with normal
OS user permissions.

## Not implemented

There is no command or subcommand discovery, version checking, integration
validation, execution, permissions system, MCP server or client, generation,
or real-backend operation. The proposed public commands beyond those above
are not implemented. In particular, this prototype cannot yet convert GitHub
CLI into MCP tools or satisfy the initial vertical-slice acceptance criteria.
Do not use it as a security boundary. See [the threat model](docs/threat-model.md)
and [roadmap](docs/roadmap.md).

Licensed under the [MIT License](LICENSE).
