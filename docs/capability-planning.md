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

This is selection planning and refusal reporting only. It does not implement
automatic integration execution.
