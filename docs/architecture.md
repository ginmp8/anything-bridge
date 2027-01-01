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
   Legacy schema 1 remains readable; schema 2 records inventory trust and source. A separate [portable v3 inventory](registry-manifests.md) stores closed metadata-only descriptors.
   Updates share a writer lock and atomically replace the live file; a previous
   valid state is available for explicit recovery. Import only replaces inventory.
3. **Authorization and execution** are separate from inventory and help.
   The legacy GitHub operation uses fixed `gh repo view` arguments for the
   exact operator-pinned repository, profile/account and executable fingerprint.
   The [scoped catalog](scoped-gateway-catalog.md) registers closed GitHub, Git
   first-parent and standard-host SDK metadata adapters, disabled initially.
   Separate client bindings require the exact integration ID, generation and
   scope fingerprint; runtime paths reauthorize before dispatch.
4. **Transport** keeps legacy single-tool stdio and HTTP separate from the
   opt-in scoped HTTP gateway and [generated stdio](generated-mcp-stdio.md).
   Stdio trusts its local launcher; generated/reference mode additionally checks
   exact local client grants. HTTP stays on literal IPv4 loopback. Scoped HTTP
   admits at most one POST per bearer and two in total; no arbitrary queue or
   caller-selected target is accepted.
5. **Reviewed integrations** include bounded loopback OpenAPI GET, one reviewed
   MCP reference tool and local notification metadata; each has its own
   [OpenAPI](reviewed-openapi.md), [reference](reviewed-mcp-reference.md), or
   [notification](notification-adapter.md) contract.
6. **Planning, generation and recovery** remain separate. [Capability planning](capability-planning.md)
   and [reviewed Skill rendering](reviewed-skill-generator.md) create no authority.
   Optional [execution receipts](execution-receipts.md) reserve operation IDs
   durably and treat interrupted outcomes as unknown, never automatically replaying them.

Adding a new operation requires a reviewed typed request/response, explicit
scope and authorization, a fixed executor, and contract tests for allowed and
denied paths. An inventory schema or tool annotation alone never authorizes
an operation. See [threat model](threat-model.md).
