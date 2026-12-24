# Scoped integration catalog and grant binding (#18)

This opt-in operator catalog is independent of the legacy one-entry
`Registry`. It does **not** create a new MCP endpoint or grant execution.
The next gateway slice must call the typed adapters through a per-client
list/call handler; discovering an entry is not proof that it ran.

## Local operator commands

Use an absolute catalog filename in a protected, existing local directory
owned by the operator. Initialization creates a new empty catalog only.
Mutations require explicit confirmation and never repair corrupt state.

```text
anything gateway-catalog init <absolute-catalog-file> --confirm
anything gateway-catalog list <absolute-catalog-file>
anything gateway-catalog register-gh <absolute-catalog-file> <id> <absolute-gh-path> <sha256> <account> <owner> <repository> --confirm
anything gateway-catalog register-dotnet <absolute-catalog-file> <id> <standard-windows-dotnet-sha256> --confirm
anything gateway-catalog enable <absolute-catalog-file> <id> --confirm
anything gateway-catalog disable <absolute-catalog-file> <id> --confirm
anything gateway-catalog remove <absolute-catalog-file> <id> --confirm
```

Registration checks the selected executable identity without launching it.
Only the fixed repository metadata and SDK inventory integration kinds
are accepted. The .NET operator command checks the standard administrator-managed
Windows host; it does not accept a caller-selected executable, project,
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
The other recognized kind is `dotnet_sdk_inventory`. No caller argument mapping
or additional fields are recognized. File parsing validates descriptor shape,
not executable bytes or publisher trust. A future adapter must revalidate the
actual executable identity and, for .NET, the supported standard host before
any execution.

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

For the future HTTP gateway, list and call must be filtered dynamically by
the authenticated principal and current binding. Do not register the entire
catalog through a global MCP `ToolCollection`, because that collection can
augment list results and take precedence over the scoped call handler.
No generic shell, caller-selected commands, raw stored tokens or automatic
execution authority is added here.

## Verification

Run the exact-revision Release suite using the existing project commands.
The catalog and scope fixtures use private temporary operator files,
synthetic digests, inert identities, and catalog/grant mutations. The
operator CLI check uses a fingerprint-only gh fixture (and checks standard
Windows host registration where available), not a live authenticated command.
Actual multi-integration HTTP calls through two typed adapters require their
own tests and evidence; this lot alone does not complete #18.
