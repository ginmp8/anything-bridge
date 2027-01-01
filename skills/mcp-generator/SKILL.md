---
name: mcp-generator
description: Generate and review Anything Bridge's fixed inventory-only MCP descriptors for GitHub metadata, .NET SDK inventory, or reviewed Git history. Use for supported MCP adapter generation or schema contract checks.
---

# MCP generator

## Activation and non-use

Use only for the generator contracts visible in current `anything --help`. Read this skill's [offline contract](references/contract.md) first. Missing CLI, registry, schema, executable pin, or required host means report the prerequisite and stop. Generation is passive. Do not generate arbitrary CLI adapters, install or pair a client, start a service without approval, or infer that a descriptor grants authority. Canonical stdio reference: [source](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/generated-mcp-stdio.md).

## Supported workflow

- `generate mcp gh` emits the fixed `github_repository_metadata` descriptor.
- `generate mcp dotnet` emits the unchanged fixed `dotnet_sdk_inventory` descriptor. `generate mcp dotnet-version` emits the distinct closed `dotnet_sdk_version` descriptor using only fixed `--version`; invocation requires its separately registered, enabled catalog generation and exact client grant.
- `generate mcp git <absolute-schema-registry-file> <schema-id>` accepts only a reviewed version 1 `git rev-list` schema for standard Git. The typed tool is `git_recent_first_parent_commits`, with fixed `HEAD`, first-parent traversal, and a maximum of five commit IDs.
- `generate mcp git-metadata` emits the separately opted `git_recent_first_parent_metadata` descriptor for up to five commit IDs, committer timestamps, and actual parent ID lists. It has its own catalog kind, generation, and grant.
- Treat each output as version 1 inventory-only JSON with a closed, empty caller input schema. It is not an executable manifest, grant, or client configuration.
- For service operation, separately register the exact typed integration, explicitly enable it, and configure a distinct scoped grant for the intended local client. Follow the [offline contract](references/contract.md) and canonical [catalog and grants](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/scoped-gateway-catalog.md); never broaden a binding to make a test pass.

For a reviewed local OpenAPI GET, follow the separate [review and grant workflow](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-openapi.md). The operator chooses one operation, literal IPv4 loopback origin, allowed fields, and expiry; typed caller arguments cannot select the request target or grant. This is not arbitrary CLI generation, and unsupported schemas or authentication are rejected.

The fixed generated server reconstructs known descriptors from code. It does not interpret a generated file as arbitrary commands. There is no shell fallback, dynamic argv, remote pairing, or generated HTTP Git tool. See [contract source](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/src/AnythingBridge.Cli/GeneratedMcpContract.cs) and [CLI syntax](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/src/AnythingBridge.Cli/Program.cs).

## Versions and limits

Generated descriptor contract version is 1. Git schema registry version is 1. Tool names and adapter mappings are fixed by this source snapshot; their format versions are not a release/version guarantee. Standard Git first-parent read is available on supported Linux x64/arm64 and Windows hosts; .NET SDK inventory and the separately granted .NET version inspection are available only from the standard Windows or Debian/Linux host. Other platforms fail closed. Read the contract for exact pin, path, grant, output, and residual race limits.
