# Scoped integration catalog and grant binding (#18)

This opt-in operator catalog and scoped HTTP gateway are independent of the
legacy one-entry `Registry` and single-tool HTTP endpoint. Catalog registration
and discovery alone do **not** grant execution; a separate exact per-client
binding and request-time reauthorization are required.

## Local operator commands

Use an absolute catalog filename in a protected, existing local directory
owned by the operator. Initialization creates a new empty catalog only.
Mutations require explicit confirmation and never repair corrupt state.

```text
anything gateway-catalog init <absolute-catalog-file> --confirm
anything gateway-catalog list <absolute-catalog-file>
anything gateway-catalog register-gh <absolute-catalog-file> <id> <absolute-gh-path> <sha256> <account> <owner> <repository> --confirm
anything gateway-catalog register-dotnet <absolute-catalog-file> <id> <standard-dotnet-sha256> --confirm
anything gateway-catalog register-dotnet-version <absolute-catalog-file> <id> <standard-dotnet-sha256> --confirm
anything gateway-catalog register-git <absolute-catalog-file> <id> <absolute-schema-registry-file> <schema-id> <absolute-repository-root> --confirm
anything gateway-catalog register-git-metadata <absolute-catalog-file> <id> <standard-git-sha256> <absolute-repository-root> --confirm
anything gateway-catalog enable <absolute-catalog-file> <id> --confirm
anything gateway-catalog disable <absolute-catalog-file> <id> --confirm
anything gateway-catalog remove <absolute-catalog-file> <id> --confirm
```

Registration checks the selected executable identity without launching it.
The accepted fixed integration kinds are GitHub repository metadata, SDK
inventory, SDK version, reviewed Git first-parent commit IDs, and Git
first-parent metadata. The commit-ID route requires an existing reviewed schema
registry record for the fixed Git adapter; metadata pins the standard Git
executable and exact repository root. The .NET operator command checks the
standard administrator-managed
Windows or Debian/Linux host for the current platform; it does not accept a caller-selected executable, project,
build/test command, arguments, or execution directory. GH registration pins
the resolved executable and exact account/owner/repository scope; it does
not authenticate an account or create a grant.

A newly registered integration is disabled with a fresh opaque generation.
The list output is an operator display, not an import or authorization format.
It includes the ID, generation in N GUID format, exact configuration, enabled
state and a SHA-256 scope fingerprint. The separate `Registry` and legacy
grant file are unaffected. A bounded version-1 catalog (32 KiB, at most 16 entries) is reloaded on policy use.
The catalog file has exactly `version` and `integrations`; each row has `id`,
`generation`, `kind`, `enabled`, `executablePath`, and `sha256`, plus
`account`, `owner`, and `repository` only for `github_repository_metadata`.
The Git kinds are `git_recent_first_parent_commits` (adds `repositoryRoot`,
`schemaId`, and `schemaSha256`) and `git_recent_first_parent_metadata` (adds
only `repositoryRoot`). The recognized .NET kinds are `dotnet_sdk_inventory`
and `dotnet_sdk_version`;
they have the same closed six-field catalog row shape but distinct kind,
generation, fingerprint, and exact client grant. No caller argument mapping
or additional fields are recognized. File parsing validates descriptor shape,
not executable bytes or publisher trust. The typed runtime adapters revalidate
actual executable identity and, for .NET, the supported standard host before
execution.

The versioned canonical fingerprint includes the ID, generation, integration kind, pinned path
and hash, and typed scope fields; enabled state is intentionally excluded.
Disabling an entry withdraws it; explicitly re-enabling the same generation
and exact scope allows an otherwise valid existing binding again. Changing
the scope while keeping an ID and generation changes the fingerprint and
invalidates the old binding. Removing and re-registering an ID creates a
new generation, also invalidating its old binding.

## Separate scoped grant file

The policy reader accepts a different operator-owned versioned JSON grant
file. It does not accept a legacy HTTP grant file as scoped authority and
does not derive grants from catalog entries. Each client has its own
independent generated 32-byte bearer token. Store only the SHA-256 digest
of the decoded token bytes, not the raw token. Grant individual integration
IDs using the exact generation and fingerprint from the operator display.

Illustrative shape (replace placeholders with actual values and a short
explicit UTC expiry):

```json
{
  "version": 1,
  "clients": [
    {
      "id": "local-client-a",
      "tokenDigest": "<64 hex digest>",
      "expiresUtc": "<explicit UTC timestamp>",
      "scopes": [
        {
          "id": "repo-metadata",
          "generation": "<32 hex GUID in N format>",
          "scopeFingerprint": "<64 hex fingerprint>"
        }
      ]
    }
  ]
}
```

Use an atomic replacement in the protected directory to update or revoke
grants. The file is bounded to 32 KiB, 16 clients, 16 scopes per client and
64 total scopes, and is strictly parsed; malformed, ambiguous, missing
or expired entries cannot confer execution. A client receives only enabled
catalog entries for which it has a matching exact binding. A later dispatch
must reauthorize against freshly read catalog and grant state; it must not
trust the previously listed descriptor. Missing, disabled, changed-scope,
withdrawn and unauthorized items all fail closed without exposing which
condition applied. A valid client may be authenticated but have no visible
integrations.

The catalog and grant files are separate operator-controlled snapshots. Both
are read afresh, and the exact scope binding prevents a catalog mutation from
silently broadening an existing grant. They are not a cross-file transaction
or a tamper-proof audit/rollback anchor. Protect the parent directory and
files using OS access controls. Catalog writes use a same-directory staged
replacement under a bounded cooperative file lock; a missing or invalid
catalog is not automatically recreated by mutations. Lexical/local-drive and
reparse-point checks cannot prove a Unix mount is physically local or prevent
hostile filesystem changes. Changes after the final check or already
admitted operations are not guaranteed to be stopped by external file
replacement; same-user/administrator tampering and filesystem races remain
outside the trust model.

On supported Linux x64/arm64 hosts, scoped catalog and grant reads (including
legacy HTTP credentials) require an identity-checked regular file. Final
symbolic links, FIFOs and device files are rejected without waiting for a FIFO
writer. This does not replace operator-owned, private parent directories or
change client authorization, grant formats, writer locks or atomic updates.

## Opt-in local scoped gateway

After explicitly enabling intended integrations and provisioning the separate
scoped grants, launch the endpoint using two different protected local files:

```text
anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> --confirm
anything serve-http-scoped <port> <absolute-catalog-file> <absolute-scoped-grants-file> --receipt-directory <absolute-initialized-directory> --confirm
```

Connect to `http://127.0.0.1:<port>/mcp` using MCP Streamable HTTP and the
client's independent 64-hex bearer token. Do not forward or expose the service
outside literal loopback. The server accepts at most one authenticated POST
per bearer and two in total. Distinct authenticated clients may each occupy
one backend slot within the same global two-call cap. Excess calls fail busy
without queueing; the backend independently enforces both limits. By default,
requests carrying the legacy `Anything-Bridge-Operation-Id` receipt header are
rejected with HTTP 400. Durable receipts are enabled only when the operator
passes an already initialized, separate private local directory with `--receipt-directory`. Initialize only with `anything init-scoped-http-receipts <absolute-directory> --confirm`; legacy storage is rejected.
With that option, exactly one lowercase 32-hex GUID header is accepted on POST;
only an authorized fixed-tool call can consume it. Initialization, list and
other non-tool requests never write receipts. Admission follows current
authorization and exact scope validation, then the same scope is reauthorized
after the durable begin and immediately before adapter dispatch. Revocation,
scope change or cancellation at that point interrupts the receipt and launches
no adapter. The SDK
handlers list only tools matching current bindings; their names are exact catalog IDs, accept no arguments, and are not
registered in a global `ToolCollection`. Calls select the current exact
integration and reauthorize immediately before typed adapter dispatch. The
repository metadata adapter targets only its operator-pinned CLI, profile,
account and repository; the .NET adapter targets only the standard Windows or
Debian/Linux host for the current platform and its fixed `--list-sdks` or
`--version` operation. The Git first-parent adapters use fixed reviewed
commands against the pinned repository root, not arbitrary Git arguments.
Unsupported platforms fail before process start. Unknown or unauthorized tool IDs
and invalid arguments fail closed. No generic shell, caller-selected commands,
raw stored tokens, or automatic execution authority is added here.

The scoped endpoint reuses the local receipt journal without changing its
record format. Receipt keys are globally reserved and bind an opaque
domain-separated digest of client credential and exact scope; the journal does
not store bearer material, scope paths, arguments or results. Completed,
failed, interrupted and unknown outcomes cannot be retried with the same
operation ID, and no status or result lookup is exposed. This provides no
external interactive pairing, OAuth, write operation or automatic replay
or cancellation of admitted operations on later grant-file replacement. A
revocation or altered binding observed at the final scoped check prevents that
dispatch; a file replacement during subsequent adapter preflight or after
admission is not an atomic revocation/start boundary. The adapter's original
pin/account and process-start validation remain separate safeguards.

## Verification

Run the exact-revision Release suite using the existing project commands.
The catalog and scope fixtures use private temporary operator files,
synthetic digests, inert identities, and catalog/grant mutations. The
operator CLI check uses a fingerprint-only gh fixture (and checks standard
Windows host registration where available), not a live authenticated command.
The scoped HTTP fixture creates two independent official SDK clients and
separate exact bearer grants. Both call the production repository-metadata
adapter with distinct pinned inert test files and a credential-free profile;
its test-only starter checks the exact real invocation before substituting
an inert local fixture process, and the real backend captures and parses
its output. On supported Windows and Debian/Linux hosts, the independent
client calls the actual standard pinned .NET host through the real bounded
runner; the fixture checks the fixed `--list-sdks` invocation and parsed
inventory. Unsupported platforms deny before launch. SDK discovery, guessed
IDs, malformed
arguments, hot changes to scope and generation, revocation, disabled/removed
items, independent dispatch while another client is held, the one-per-bearer
and two-total non-queueing POST limits, slot recovery after release, exception
and cancellation, and default receipt-header rejection are exercised. The
receipt-enabled inert HTTP fixture checks keyed dispatch, duplicate rejection
across clients, post-admission revocation without adapter launch, and scoped
receipt recovery through the existing journal. Two distinct
authorized clients can occupy the full POST cap; a third receives HTTP 429
without dispatch. These are local/hosted fixture tests, not evidence
of an authenticated external gh account or clean-machine pairing; consult
exact-revision CI before claiming a pass. #18 dependencies and release
acceptance remain open.
