# Offline generator contract

Generation emits fixed version 1 inventory-only descriptors with closed empty caller input. It does not generate arbitrary adapters, interpret descriptor files as commands, or grant authority. There is no shell fallback, dynamic argv, remote pairing, or generated HTTP Git tool.

Fixed mappings: `gh` → `github_repository_metadata`; `dotnet` → `dotnet_sdk_inventory`; `dotnet-version` → `dotnet_sdk_version` (separately registered, enabled, and granted); reviewed version 1 `git rev-list` schema → `git_recent_first_parent_commits` (fixed HEAD, first-parent, at most five IDs); `git-metadata` → separately opted `git_recent_first_parent_metadata` (at most five IDs, committer times, actual parent IDs). Tool names and mappings are source-snapshot contracts, not release promises.

Service use requires separate exact integration registration, enablement, and scoped client grant. Reviewed OpenAPI is a separate operator-selected typed GET on literal IPv4 loopback with allowed fields and expiry; callers cannot choose its target or grant. Missing prerequisites mean stop. Do not install or pair clients or start services without authorization.

Canonical details: [generated stdio](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/generated-mcp-stdio.md), [catalog and grants](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/scoped-gateway-catalog.md), and [OpenAPI review](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-openapi.md).
