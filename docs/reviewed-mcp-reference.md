# Reviewed local MCP reference (#25)

This bounded adapter exposes one explicitly imported tool from an already
running local MCP reference server through a separate Anything Bridge stdio
server. Import and removal remain inventory operations. Import, planning,
listing and generated metadata do not create an execution grant.

For this reviewed stdio adapter, each inbound newline-delimited JSON-RPC frame
is limited to 64 KiB before the official SDK parses it. The limit applies to
UTF-8 bytes before LF, including a CR in a CRLF terminator. An oversized frame
fails closed. The adapter also parses each complete frame with strict JSON
options before forwarding it to the SDK, rejecting malformed JSON and duplicate
property names at any depth (including names that become equal after JSON
escape decoding). Rejected frames are not forwarded, and diagnostics do not
include frame contents. A valid final frame without LF remains accepted. These
checks apply only to this reviewed adapter; other stdio adapters and transports
retain their existing framing behavior.

The adapter supports one exact `http://127.0.0.1:<port>/mcp` endpoint and one
selected tool with a closed flat scalar input and output schema. It does not
launch the reference server or support generic stdio, arbitrary HTTP, remote
endpoints, redirects, prompts, resources or arbitrary tools.
Credential-shaped schema property names such as token, password, secret and
API key fields are unsupported.
New imports use manifest version 2, which stores the exact accepted schema
definitions alongside their scalar projection and verifies that they match.
Existing version 1 inventory manifests remain readable and removable, but
cannot receive a runtime grant; no automatic migration or promotion occurs.

`anything auto` can plan an exact v2 manifest as a candidate for the fixed
reviewed proxy. Planning validates only the local manifest and does not check a
grant, read a client token, contact the endpoint, or assert that remote metadata
is current. The plan requires a separate owner-private per-client grant and
operator consent. Dispatch independently checks the grant and revalidates the
server identity and selected tool schema before listing or calling it. Version
1 manifests remain inventory-only and are refused by planning.

## Inspect and import

Start the local reference server yourself. Inspect one selected tool:

```text
anything mcp-reference inspect http://127.0.0.1:43127/mcp read_status
```

Review the reported endpoint, self-reported server name and version, tool name,
input and output scalar shapes, and `schemaSha256`. The inspection output omits
server instructions, tool descriptions, prompts, resources and tool results.
The `readOnlyHint` and `destructiveHint` values are server-declared metadata;
they do not prove that a tool has no side effects.

Before starting the reviewed reference stdio adapter, an operator can check
whether current loopback metadata still matches the pinned v2 manifest:

```text
anything mcp-reference verify /private/anything/reference.json --confirm
```

Verify validates the owner-private manifest before connecting, lists metadata
through the official SDK, and compares the self-reported server name/version
and selected tool schema hashes. It rechecks that the canonical manifest bytes
did not change or disappear during review. It does not call a tool or alter
local authorization state. A successful result means only that current
metadata on that IPv4 loopback endpoint matched; it does not authenticate the
runtime server identity or establish authorization.

Import the exact endpoint, identity, tool and schema digest with explicit local
confirmation:

```text
anything mcp-reference import /private/anything/reference.json \
  http://127.0.0.1:43127/mcp reference-server 1.0.0 read_status <schema-sha256> --confirm
```

The target path is absolute, in an existing directory and must not exist yet.
The metadata manifest is owner-private. Import reconnects using the official
C# MCP SDK and verifies the exact URI, server name/version, unique tool name,
read-only and non-destructive hints, and input/output schema digest. It does
not call the tool or create permission.

Remove the imported metadata with a separate confirmation:

```text
anything mcp-reference remove /private/anything/reference.json --confirm
```

Removal does not contact or stop the reference server. Any grant bound to the
removed manifest stops matching before the adapter contacts that endpoint.

## Create and revoke a client grant

Grant creation leaves the imported manifest marked `inventory-only` with
`permissionsGranted: false`; it creates a separate authority file and does
not modify a catalog or planning result.

Create a distinct owner-private grant file for each local MCP client. Select a
unique 64-hex-character token out of band. Supply that token once on redirected
standard input to the grant command; the command stores only its SHA-256
digest. The expiry must be explicit UTC `Z`, later than now and no more than 30
days away.

```text
anything mcp-reference grant /private/anything/reference.json \
  /private/anything/client-a.grant.json client-a 2027-01-02T03:04:05Z --confirm
```

Configure only that local client’s stdio process with the matching token in
`ANYTHING_BRIDGE_STDIO_TOKEN`. Do not put the token in arguments or the grant
file. The stdio protocol does not authenticate a client identity: the local
host supplies the dedicated token, and the grant maps its digest to the
operator-selected client ID. Keep each client’s credential and grant file
separate.

Revoke a grant by deleting its validated local grant file:

```text
anything mcp-reference revoke /private/anything/client-a.grant.json --confirm
```

The adapter checks the current grant, client credential, expiry, canonical
manifest path and exact manifest-byte digest before listing the tool and
before every call. It checks again immediately before dispatch. A grant already
missing, expired, revoked, wrong-client, malformed or
mismatched at admission, or manifest removal or byte drift, denies before the
reference-server request. Revocation during the metadata review denies the
tool dispatch; it cannot retract a call already dispatched. Local files
are cooperative owner-controlled state, not a tamper-proof audit anchor or an
atomic barrier against a same-user process changing files between checks.

## Start the separate stdio adapter

Configure the local MCP client to launch:

```text
anything serve-stdio-mcp-reference \
  /private/anything/reference.json /private/anything/client-a.grant.json --confirm
```

`--confirm` is the local operator’s confirmation to start the stdio adapter.
It does not grant permission to call the reference tool. The separately
created per-client grant is required for tool listing and each call. The
adapter does not launch an executable or the reference server.

For an authorized list or call, the adapter connects directly to the pinned
literal IPv4 loopback URI. It disables proxies, cookies, default credentials
and redirects, and sends no bearer or environment credential to the reference
server. It does not resolve a host name. Before a call, it checks the server
name/version, selected tool uniqueness, read-only/non-destructive hints and
both schema digests using the same connected official SDK session used for
that call. Missing, changed or ambiguous metadata denies the call before the
upstream tool invocation.

The adapter constructs its own tool description and schemas. It never copies
reference descriptions, instructions, prompts, embedded resources or content
text. A successful result must contain only a structured object matching the
exact reviewed output shape. Text content, unsupported values, extra fields,
oversized strings/results and server error details are not forwarded. Errors
are replaced with one short fixed diagnostic.

## Supported schemas and bounds

Each schema must be a JSON object with `additionalProperties: false`, at most
16 flat properties, and only `string`, `integer`, `number` or `boolean`
properties. References, arrays, nested objects and additional schema keywords
are rejected. The input may have no properties; output must have at least one.
Required fields must name declared properties.

Runtime scalar values are checked again. Strings are limited to 4 KiB of UTF-8
data; integers must fit `Int64`; numbers must be finite and have absolute value
at most `1e100`; booleans must be JSON booleans. Validated tool-argument JSON
is limited to 8 KiB and validated output to 16 KiB. The adapter also limits the
manifest to 16 KiB, grant to 8 KiB, listed tools to 32, upstream POST bodies
to 16 KiB, upstream responses to 64 KiB, SDK requests per operation to 8, and
each operation to a 10-second cooperative deadline. Concurrent adapter
operations fail closed instead of queueing. These bounds apply to validated
arguments and upstream traffic, not to raw inbound SDK stdio framing.

## Trust boundary and remaining limitation

The reference server self-reports its name/version and tool annotations over
loopback. A process that can answer at the trusted pinned local endpoint can
impersonate the same identity and schema. The identity and digest checks detect
ordinary configuration drift; they do not authenticate the process or stop a
malicious same-identity loopback impersonator. Use only an endpoint and tool
you have explicitly reviewed and trust. The adapter does not infer harmless
behavior from read-only hints.

This is a local prototype, not a production security boundary or OS sandbox.
It is one reviewed local Streamable HTTP tool behind a local stdio adapter,
not generic MCP reference support.

## Verification

The focused test command is:

```sh
dotnet run --project tests/AnythingBridge.Tests --configuration Release -- --mcp-reference-import-tests-only
```

The fixture uses the official MCP C# SDK for both the inert loopback reference
server and local stdio client. It exercises import, per-client grant, tool
listing, a validated structured call, revocation, manifest drift/removal,
wrong credentials, expiry, identity/schema drift, redirects, scalar/result
bounds, cancellation and no credential forwarding. It is local fixture
coverage only; it does not prove process authentication, production client
pairing or safety of an arbitrary reference implementation.
