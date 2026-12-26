# Read-only capability planning (#26)

`anything plan <capability> <absolute-scoped-catalog-file>` produces stable JSON
for one exact capability name. It reads only that explicitly supplied catalog,
validates it with the existing scoped catalog reader, and checks the selected
entry's pinned executable identity using the existing adapter pin readers.
Supported names are `github_repository_metadata`, `dotnet_sdk_inventory`, and
`git_recent_first_parent_commits`.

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

`anything auto <capability> <absolute-scoped-catalog-file> <absolute-reviewed-openapi-contract-file>` is the bounded automatic planning entry point. It first applies the registry planner for the three exact built-in capability names above. A valid registry refusal other than `absent` is final, so disabled, stale, ambiguous, and invalid registry state cannot silently fall through. For an `openapi_<operation-id>` capability, it requires the explicitly supplied registry to validate, then can reuse the one explicitly supplied reviewed OpenAPI contract when its source pin is current and the operation ID matches exactly. The selection names the existing reviewed API adapter and contract digest; it does not create a contract.

Both commands are planning only. `auto` does not inspect inventory imports as approved integrations, discover or execute a CLI, install packages, invoke an API, read credentials, check grants, or start a backend. It reports `explicit_client_grant` and `explicit_operator_consent`; an operator must separately satisfy both gates through existing supported commands. API planning currently accepts one explicitly supplied reviewed contract, so it does not search for, rank, or resolve multiple API contracts. Existing MCP and CLI inputs are not automatically promoted by this slice.

Example:

```sh
anything auto openapi_readItem /absolute/path/to/scoped-catalog.json /absolute/path/to/reviewed-contract.json
```
