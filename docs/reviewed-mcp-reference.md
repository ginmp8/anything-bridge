# Reviewed local MCP reference import (#25)

This first #25 capability imports metadata from one explicitly reviewed local
MCP reference server. It does not proxy tool calls, add a scoped catalog kind,
create client grants, or execute a discovered tool.

## Inspect, import, and remove

Start the reference server yourself and record its exact endpoint, identity,
tool name, and schema digest:

```text
anything mcp-reference inspect http://127.0.0.1:43127/mcp read_status
```

Review the reported server name and version, tool name, scalar input/output
shape, and `schemaSha256`. The inspection output is data from the server. It
omits server instructions, tool descriptions, prompts, resources, and tool
results. The `readOnlyHint` and `destructiveHint` values are server-declared
metadata, not permissions.

Import only after choosing the exact values to pin. The target file must be an
absolute path in an existing directory and must not already exist. The
manifest file is created with owner-only permissions.

```text
anything mcp-reference import /private/anything/reference.json \
  http://127.0.0.1:43127/mcp reference-server 1.0.0 read_status <schema-sha256> --confirm
```

The CLI reconnects, checks the exact URI, server name/version, selected tool,
read-only/non-destructive hints, and input/output schema digest, then writes a
small owner-only version-1 metadata manifest. It never sends an authorization
header, uses ambient credentials, follows a redirect, reads proxy settings,
uses TLS, or starts another process.

Remove only the imported metadata file with an explicit confirmation:

```text
anything mcp-reference remove /private/anything/reference.json --confirm
```

Removal does not contact or stop the reference server. Invalid or oversized
manifests are not deleted.

## Accepted metadata and limits

The endpoint must use the canonical form
`http://127.0.0.1:<port>/mcp`, with an explicit port from 1024 through 65535.
The selected tool must be unique, carry `readOnlyHint: true` and
`destructiveHint: false`, and declare both input and output JSON schemas.
Each schema must be an object with `additionalProperties: false`, at most 16
flat properties, and only `string`, `integer`, `number`, or `boolean` values.
Output must declare at least one property. References, arrays, nested objects,
schema descriptions, and other keywords are rejected. The manifest records
property names and types plus separate and combined SHA-256 schema digests.

The official C# SDK client is fixed to Streamable HTTP. The operation has a
10-second deadline, at most eight HTTP requests, at most 64 KiB per response,
at most 32 listed tools, and a 16 KiB manifest. Diagnostics are short fixed
codes and do not include server error bodies or descriptions.

The import is inventory-only. It does not authorize downstream clients or
return tool results. A local reference server self-reports its identity and
annotations; a process that can answer on the pinned loopback endpoint could
impersonate those values. The URI, identity, tool name, and schema pin detect
ordinary configuration drift, but they do not authenticate the server
process. Since the imported tool cannot be called through Anything Bridge,
the manifest cannot widen execution authority.

The focused test starts an inert reference server with the official MCP C#
SDK and exercises the production CLI client against it:

```sh
dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --mcp-reference-import-tests-only
```

It covers import/removal, missing and unapproved tools/identity, schema pin
mismatch, unsupported schemas, non-read-only declarations, inventory and body
size limits, redirect rejection, proxy bypass, no credential forwarding, and
cancellation. This is local fixture evidence only. Issue #25 remains partial:
tool proxying, independent client permissions, and execution-result semantics
are not implemented.
