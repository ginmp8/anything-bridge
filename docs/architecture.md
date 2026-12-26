# Architecture

Anything Bridge uses .NET 10 and the official C# Model Context Protocol SDK
(2.4.1); the HTTP entry point also uses ASP.NET Core. The package lock files
are checked in and CI restores in locked mode. No external database or remote
gateway is required.

1. **Discovery** fingerprints an installed `gh` without executing it. PATH
   search, path components, file size and elapsed cooperative time are bounded;
   asynchronous hashing observes cancellation and link or junction components
   are resolved before the path is inventoried. The opt-in `inspect-gh`
   command separately runs `gh version`, root help, and bounded nested help
   requests from recognized built-in command sections. It produces a
   review-only inventory; it cannot add tools or grants.
   `inspect-gh-tree <pin> <root> --confirm` provides the same bounded review
   for one root listed unambiguously in complete built-in root help. Its scope
   metadata names the selected root and makes no claim outside that subtree.
2. **Inventory** holds local executable metadata, not credentials or permissions.
   Schema 1 remains readable. Schema 2 records inventory trust and source.
   Updates share a writer lock and atomically replace the live file; a previous
   valid state is available for explicit recovery. Import only replaces inventory.
3. **Authorization and execution** are separate from inventory and help.
   The only operation, `github.repository.metadata`, validates the exact
   repository, the local operator's expected GitHub account, and the executable
   fingerprint. It uses fixed `gh repo view` arguments and an ephemeral in-process
   grant rechecked at dispatch. Output and lifetime are bounded.
4. **Transport** exposes only that operation, with no caller-supplied tool
   arguments. Stdio trusts the local launcher. HTTP is stateless and accepts a
   single operator-provisioned bearer token or distinct local client grants on IPv4 loopback. Each server admits
   one backend call at a time. No transport can broaden the configured repository.

Adding a new operation requires a reviewed typed request/response, explicit
scope and authorization, a fixed executor, and contract tests for allowed and
denied paths. An inventory schema or tool annotation alone never authorizes
an operation. See [threat model](threat-model.md).
