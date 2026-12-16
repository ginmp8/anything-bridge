# Architecture

The application is a .NET 10 console program with no third-party runtime
dependencies. Passive discovery searches a bounded portion of `PATH` and
fingerprints a matching executable without invoking it. The JSON catalog
contains only a schema version and untrusted inventory metadata. A lock
serializes cooperating writers and a same-directory temporary file is renamed
into place; unsupported or malformed catalog versions are rejected rather
than overwritten.

Discovery, catalog data, validation, authorization, and execution are distinct
trust domains. A catalog entry is not a permission. The only implemented
execution path is `github.repository.metadata`: it validates a client and an
exact owner/repository pair, requires an explicit in-memory grant bound to the
`gh` fingerprint, and checks the grant again atomically at process start. It
launches only the fixed read-only `gh repo view` command with structured
arguments, bounded output, timeout, and process-tree cancellation. The final
fingerprint check cannot prevent a replacement race before the OS opens the
executable.

There is no durable grant storage, CLI grant workflow, or MCP protocol code.
The real GitHub backend has not been exercised against GitHub. A future gateway
should use the official MCP SDK and must preserve client-specific grants and
the existing dispatch checks.
