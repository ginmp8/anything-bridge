# Read-only capability planning (#26)

`anything plan <capability> <absolute-scoped-catalog-file>` produces stable JSON
for one exact capability name. It reads only that explicitly supplied catalog,
validates it with the existing scoped catalog reader, and checks the selected
entry's pinned executable identity using the existing adapter pin readers.
Supported names are `github_repository_metadata`, `dotnet_sdk_inventory`, `dotnet_sdk_version`, and
`git_recent_first_parent_commits`, and `git_recent_first_parent_metadata`.

A unique enabled exact entry is reported as a `candidate` with reason
`unique_enabled_exact_catalog_match`. The plan always reports
`explicit_client_grant` and `explicit_operator_consent` as required. It does not
read or accept a credential, inspect a client's grant, invoke an adapter, or
start a server. `execution` remains `not_started`; a candidate is not an
authorization or an execution request.

Refusals include `absent`, `stale_pin`, `ambiguous`, `denied_disabled`,
`catalog_invalid_or_unavailable`, and `no_backend`. A refused plan has no
selection. Unsupported discovery text, CLI help, arbitrary URLs, commands,
credentials, and private-data searches are not inputs to this planner. It does
not infer an OpenAPI or application adapter from a file or description.

Example:

```sh
anything plan github_repository_metadata /absolute/path/to/scoped-catalog.json
```

`anything auto <capability> <absolute-scoped-catalog-file> [<absolute-reviewed-openapi-contract-file> | --openapi-contract <absolute-file>] [--mcp-reference <absolute-file>] [--command-schema-registry <absolute-file> --schema-id <id>] [--notification-manifest <absolute-file>]` supports catalog-only planning and optional reviewed sources. The legacy positional OpenAPI contract form remains supported. The positional contract and `--openapi-contract` cannot be combined or repeated. All supplied file paths must be absolute. The fixed order is: exact approved scoped catalog match; exact MCP reference inventory match; exact reviewed command-schema match; exact notification read; exact `openapi_<operation-id>` contract match. The command-schema options must appear together, use absolute registry paths, and may not repeat. Unknown options are rejected. Explicit sources are validated before selection, so malformed, stale, unsupported, ambiguous, denied, or nonmatching supplied state fails closed. A valid registry refusal other than `absent` is final, so disabled, stale, ambiguous, and invalid scoped catalog state cannot fall through. The OpenAPI contract is reused only when its source pin is current and operation ID matches exactly. If an OpenAPI capability reaches the OpenAPI source without a supplied contract, it refuses with `openapi_source_missing`; it does not search for one.

`--mcp-reference` accepts only a strict local import manifest. An exact v1 match remains `inventory_only_unsupported`. An exact current v2 manifest can produce a `reviewed_mcp_reference_proxy` candidate because the bounded runtime adapter is implemented. The candidate generation is the SHA-256 digest of the exact local manifest bytes, so equal schemas at different endpoints cannot share a generation. This candidate reports an independent owner-private per-client MCP grant and explicit operator consent as requirements. Planning reads only local manifest bytes: it does not inspect a grant or credential, contact the endpoint, install packages, or establish that remote metadata is still current. Separate dispatch checks the grant and revalidates pinned server identity and tool schema before use. The candidate is not permission or execution.

`--notification-manifest` applies only to `notification_get_server_information` and `notification_get_capabilities`. It accepts the fixed reviewed notification manifest only when active and when the local `/usr/bin/gdbus` fingerprint matches. Planning hashes that fixed executable and reads the manifest; it does not inspect the session address or access D-Bus. A candidate still requires explicit operator consent before a separate read.

`--command-schema-registry` with `--schema-id` accepts only an existing strict registry record that passes `GeneratedMcpContract.TryCreateReviewedSchema("git", ...)` for the fixed `rev-list` adapter and whose pinned default Git host still matches. It supports only `git_recent_first_parent_commits`; it does not turn inventory schemas into commands. The candidate generation is the canonical SHA-256 fingerprint of the reviewed schema. It is inventory and review output only: repository scope, registration, enable state, the exact client grant, and explicit consent all require separate operator review. Planning does not inspect a repository or grant, read credentials, execute Git, or claim a current grant.

When that explicit Git schema source and a unique enabled catalog entry for the same capability are both present, the catalog entry must carry the same schema ID, canonical schema digest, and current executable pin as the explicit reviewed record. A mismatch refuses planning; it cannot be bypassed by the lower-priority schema source. Catalog-only planning and schema-only planning with no exact catalog entry retain their existing behavior. `auto` makes this choice from one observed catalog snapshot.

Both commands are planning only. `auto` does not discover or execute a CLI, install packages, invoke an API, read credentials, check client grants, or start a backend. Scoped and OpenAPI candidates report `explicit_client_grant` and `explicit_operator_consent`; notification candidates report explicit operator consent; eligible v2 MCP candidates report an independent MCP grant and operator consent, while v1 references remain refused. Reviewed Git schema candidates report `explicit_client_grant` and `explicit_operator_consent`, require separate operator review, and do not report a current grant. API planning accepts the one positional reviewed contract and does not search or rank contracts. No ambient source discovery occurs. Diagnostics contain fixed codes and messages, not source text, credentials, or local paths.

Example:

```sh
anything auto openapi_readItem /absolute/path/to/scoped-catalog.json /absolute/path/to/reviewed-contract.json
anything auto github_repository_metadata /absolute/path/to/scoped-catalog.json
anything auto openapi_readItem /absolute/path/to/scoped-catalog.json --openapi-contract /absolute/path/to/reviewed-contract.json
```
