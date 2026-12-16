# Architecture

The current application is a .NET 10 console program with no third-party
runtime dependencies. Passive discovery searches `PATH` and hashes the first
accessible matching executable; it never invokes it. The JSON catalog contains
only a schema version and untrusted inventory metadata. A lock serializes
writers and a same-directory temporary file is renamed into place; unsupported
or malformed catalog versions are rejected rather than overwritten.

Discovery, catalog data, validation, authorization, and execution are distinct
trust domains. Only the first two exist today. A catalog entry is not a
permission, and future execution must independently validate identity and
authorization at the point of use. Hashing alone cannot guarantee executable
identity in the presence of replacement or filesystem races.

No MCP protocol code is implemented. A future gateway should use the official
MCP SDK and must not expose execution until authentication, resource-scoped
authorization, process isolation and output handling are demonstrably safe.
