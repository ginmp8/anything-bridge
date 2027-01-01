# Reviewed local OpenAPI GET

`inventory openapi` remains an offline metadata inventory. It cannot call an
API, create a reviewed contract, or grant authority. The separate `openapi
review` command creates one versioned contract for an explicitly selected
operation and pinned loopback origin. Review output is not an execution grant.

## Closed supported subset

The reviewed adapter accepts OpenAPI 3.0.x or 3.1.x JSON documents up to 1 MiB.
The document must use only the supported declarations below. It is rejected
when the parser finds an unsupported declaration instead of guessing how it
should behave.

- The document has `info.title`, `info.version`, and `paths`.
- Each path contains one GET operation. Non-GET methods, `servers`, request
  bodies, callbacks, and path-level parameter inheritance are unsupported.
- GET parameters are operation-level `path` or `query` scalars of type
  `string`, `integer`, `number`, or `boolean`. A path parameter must be
  required and match one path placeholder. Parameter names are unique. A
  query string may additionally declare an `enum` of 1–16 distinct strings;
  each value must be nonempty, at most 512 characters, and contain no control
  characters. Other parameter constraints and enums are unsupported.
- The operation declares a `200` JSON object response and at least one
  explicit 4xx or 5xx JSON object response. Schemas must set
  `additionalProperties` to `false`; properties are scalar and use the same
  four types. References, arrays, nested objects, formats, constraints,
  defaults, and other response codes are unsupported.
- `$ref`, `security`, `securitySchemes`, and header declarations are rejected.
  No OpenAPI security scheme or HTTP header is interpreted.

At review time, the operator supplies a comma-separated response-field
allowlist. The fields must exist in the selected `200` schema. The generated
contract stores the allowlist, parameter and response shapes, error response
shapes, source file path and SHA-256, operation ID, path, pinned origin, and
review time. Common credential and personal-data field names are rejected if
selected. At dispatch, only allowlisted fields are copied to output; extra
response properties are discarded. The operator must still inspect the
meaning of every selected field before granting it.

Contracts without enums retain v1 canonical bytes and grant hashes. A reviewed
string enum uses additive contract v2, which binds the enum to the source hash
and reviewed contract digest. MCP advertises the finite choices, and execution
checks membership before constructing an HTTP request. Review and the separate
explicit grant are still required.

## Review, grant, and call

Use absolute local file paths. The pinned origin must be literal
`http://127.0.0.1:<port>`, with an optional simple
base path. `localhost`, DNS names, remote addresses, HTTPS, implicit ports,
queries, and fragments are rejected.

```text
anything openapi review /absolute/items.json readItem http://127.0.0.1:8080/api id,label /absolute/read-item.reviewed.json --confirm
anything openapi grant /absolute/read-item.reviewed.json /absolute/read-item.grant.json <expiry-utc-Z> --confirm
anything openapi call /absolute/read-item.reviewed.json /absolute/read-item.grant.json < /absolute/params.json
anything serve-stdio-openapi /absolute/read-item.reviewed.json /absolute/read-item.grant.json --confirm
anything openapi revoke /absolute/read-item.grant.json --confirm
```

`review` writes a contract only. The separate grant command binds one
operation to the canonical reviewed-contract hash and an expiry within 30
days. Every CLI or MCP call reloads the contract, rehashes and reparses its
source document, and checks the grant immediately before dispatch. A changed
spec, absent or expired grant, revoked grant, malformed contract, or invalid
parameter set denies the request before HTTP.

On Linux x64/arm64, macOS x64/arm64, and Windows, the local source, contract,
and grant must be regular files. Reads capture the existing file identity,
validate the byte limit, open that same object without following a final
symlink, enforce the bound while reading, and recheck both the open handle and
path identity afterward. macOS uses a nonblocking open so a FIFO cannot hang a
read. Unsupported Linux architectures and unavailable identity APIs fail
closed. The existing atomic writer for a new destination is unchanged. These
controls do not provide atomic path-to-file binding for every parent-directory
race or an atomic check-to-call guarantee.

The CLI reads a bounded JSON object from stdin. The MCP stdio server rejects
raw JSON-RPC frames above 64 KiB before the SDK parser and does not dispatch
the rejected frame or subsequent buffered frames. MCP exposes one closed tool
whose input and output schemas come from the contract. Neither can choose an
HTTP method, host, port, path, header, or grant.

The MCP launcher `--confirm` is a local operator decision to start the stdio
server. It does not provide data-plane API authority. The separate reviewed
OpenAPI grant controls the API call. This slice has no bearer-token support,
no API-key support, and no other authentication support. OpenAPI security
declarations and header parameters are rejected. Do not put credentials in
path or query values.

## Dispatch bounds and output

The executor creates a fresh HTTP client with proxy use, cookies, and default
credentials disabled. It connects directly to the pinned loopback IP literal,
does not resolve hostnames, and does not follow redirects. Requests are GETs
with no body. Calls time out after five seconds. Parameter input is capped at
8 KiB and response data at 64 KiB.

Success returns only the selected scalar JSON fields. Non-200 responses,
redirects, malformed or oversized data, and transport errors return a generic
failure. Error response bodies, exception text, headers, unlisted response
fields, and process environment credentials are not returned to CLI or MCP
clients.

This is a local API adapter, not a general OpenAPI client. It does not support
external hosts, TLS, bearer or other auth models, headers, request bodies,
references, arrays, nested objects, schema formats or constraints, redirects,
or automatic discovery of a server authority.
