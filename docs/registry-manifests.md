# Versioned legacy registry manifests and recovery (#5)

The legacy Registry is an inventory of at most one GitHub CLI executable.
It is separate from the scoped gateway catalog, the HTTP client grant files,
and the repository metadata authorization policy. Registration, discovery,
import and restoration do not authenticate an account or grant execution.

## Supported formats

Each document is bounded to 32 KiB and must be valid UTF-8 JSON without a byte-order mark. Property
names are case-sensitive and must be unique. Unknown fields (including any
attempt to embed grants, commands, capabilities or policy references) and
unsupported versions are rejected rather than carried into live inventory.

On supported Linux x64/arm64, snapshot reads use a nonblocking no-follow
regular-file handle with an identity check. A FIFO or final-component symlink
is rejected before parsing; missing catalogs retain the existing empty-state
contract. The operator still controls the directory: this is not a
tamper-proof filesystem containment boundary, and it does not establish
equivalent special-file rejection on Windows or macOS.

A legacy version 1 document contains exactly `version` and `integrations`
and can additionally contain legacy `source` or `trust` string/null
fields. Their values are **ignored** during ordinary import/export; they
cannot authorize execution. An empty inventory or a single entry is valid.

A version 2 document explicitly carries `version`, `integrations`, `trust`
and `source`. Its trust must be `inventory-only`; its source is one of
`local-discovery`, `local-removal`, `import`, `restore`, `legacy` or
`empty`. An integration contains only `name`, `executablePath` and
`sha256`; normal executable-identity validation requires the canonical
absolute platform-specific gh path and a 64-hex fingerprint. The stored
fingerprint is a descriptor, not a publisher signature, permission or
verification of the current executable bytes.

For example, a version 2 empty registry is:

```json
{"version":2,"integrations":[],"trust":"inventory-only","source":"empty"}
```

The SDK gateway's separate typed catalog and independently scoped grants
are documented in [scoped gateway catalog](scoped-gateway-catalog.md).
Read-only metadata tool descriptions can be inspected using the existing
`inventory github-metadata-descriptor` command; that output is not a
registry document and cannot be imported as one or used as a policy
reference. The legacy Registry format remains closed to these fields. The
separate portable inventory format below carries descriptors without changing
Registry or the scoped gateway.

## Portable inventory manifest v3

Use an explicit file path for the independent portable inventory:

```text
anything inventory-manifest list <absolute-file>
anything inventory-manifest inspect <absolute-file> <id>
anything inventory-manifest register <absolute-file> <id> <absolute-executable> <sha256> <capabilities-csv|-> <policy-refs-csv|-> --confirm
anything inventory-manifest update <absolute-file> <id> <absolute-executable> <sha256> <capabilities-csv|-> <policy-refs-csv|-> --confirm
anything inventory-manifest unregister <absolute-file> <id> --confirm
anything inventory-manifest import <absolute-file> <source-file> --confirm
anything inventory-manifest export <absolute-file>
anything inventory-manifest restore <absolute-file> --confirm
anything inventory-manifest restore-exact <absolute-file> --confirm
```

V3 is a separate file with `version`, `trust: inventory-only`, and up to 16
`integrations`. Each entry has a unique `id`, absolute canonical
`executablePath`, 64-hex `sha256`, a closed list of capability identifiers,
`policyReferences`, and a constrained `source` (`local-registration`,
`import`, `migration`, or `restore`). Supported capability
identifiers are `github_repository_metadata`, `dotnet_sdk_inventory`,
`github_cli_help_inventory`, `dotnet_sdk_version`,
`git_recent_first_parent_commits`, and `git_recent_first_parent_metadata`.
Older readers that do not recognize the additional descriptors refuse them
without changing stored inventory. These identifiers describe inventory only. The
manifest stores no command or arguments and never launches an executable.
Policy references are bounded opaque IDs; the importer neither resolves nor
applies them. Imports do not modify Registry, scoped catalogs, generations,
grants, or policies.

Valid strict v1/v2 Registry manifests migrate to v3 identity-only entries with
empty capabilities and policy references, marked `migration`. V1 legacy
trust/source claims remain ignored. Unknown fields, unsupported versions,
duplicate properties, invalid typed descriptors, and capability or policy
injection are rejected before the target changes. The legacy Registry
continues to accept only v1/v2 and retains its existing one-GH-entry contract.

V3 mutations serialize through a cooperative adjacent lock and atomically
promote a same-directory stage, preserving the prior promoted snapshot as
`<file>.previous.json`. Updates replace an existing ID only; registration rejects duplicates. List and inspect return named capability identifiers, not enum ordinals. Corrupt live state blocks registration, update, removal, and import. `restore` normalizes validated backup entries with restore provenance;
`restore-exact` promotes the validated backup bytes and leaves that backup
unchanged. Missing or invalid backup data cannot overwrite live state. This
is local cooperative locking, not protection from privileged same-user edits,
hostile filesystem aliases, or power loss.

## Operator commands

```text
anything discover gh
anything register gh
anything list
anything manifest export
anything manifest import <manifest-file> --confirm
anything unregister gh --confirm
anything manifest restore --confirm
anything manifest restore-exact --confirm
```

Portable definitions use `inventory-manifest` with their own explicit file
path; these commands do not target the legacy Registry file.

These commands operate on the current user's Registry. Use a disposable
test registry for experiments; do not import or unregister against the
operator's real registry just to demonstrate recovery. Exporting a
validated catalog is passive. Import accepts only valid inventory and
normalizes it to version 2 with `source: import`; legacy v1 export
normalizes to `source: legacy`. Normal mutations refuse to overwrite
a corrupt or unsupported current file. They preserve the prior promoted
catalog at `registry.previous.json`, not an arbitrary stage file.

There are two explicit recovery modes, both using the same cooperative
local writer lock and a validated bounded backup snapshot:

- `restore --confirm` writes normalized version 2 inventory with
  `source: restore`, regardless of the validated backup's original
  formatting and version.
- `restore-exact --confirm` stages the exact validated backup bytes and
  atomically promotes them as the current file, preserving the original
  formatting, version and provenance bytes without modifying or rotating
  the backup. If the original is v1 and contains ignored legacy
  trust/source fields, those raw bytes can be recovered, but read/export
  still treats the document as legacy inventory. No execution grant is
  obtained.

Both modes can recover a corrupt live file when the backup is valid. A
missing, malformed, unsupported, oversized or semantically invalid backup
is rejected before modifying the live or backup contents. A restored file
is parsed again on subsequent reads. Neither mode imports, changes, or
restores grant state.

The bounded writer creates an exclusive stage file in the same directory,
sets owner-only creation permissions on Unix (Windows inherits the
directory ACL), flushes it and promotes it with a filesystem rename or
replace. It only cleans up a stage it created. Cooperative writers serialize
under the same lock; readers can observe a complete promoted snapshot
rather than a partially written stage. This is not a power-loss journal,
a cross-file transaction with grants, a defense against privileged
same-user editors, or proof against hostile filesystem aliases. The
operator must protect the registry directory.

## Reproducible validation

Run the exact-revision Release suite:

```text
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

Registry fixtures use disposable local files, synthetic identities and
actual Registry operations. They check v1/v2 compatibility, incompatible
and corrupt documents, duplicate/unknown/case-spoofed properties, backup
preservation, normalized and exact restoration, and grant denial.
Existing independent writer/process interruption fixtures demonstrate
cooperative serialization, orphan stage behavior and recovery. Verify
the exact hosted CI results before claiming execution or a platform pass;
the tests do not invoke a live authenticated gh account, establish a
production security boundary, or close the roadmap on their own.

The strict manifest suite also runs an independent-process crash acceptance
fixture. One owned test child pauses after closing a staged generation while
holding the registry lock; a second process attempts a save and a third exports
the still-promoted bytes. The test terminates only the stage-owner process
handle, verifies the waiting writer proceeds, then starts a separate exact
restore process and compares live and backup bytes. The orphan stage remains
unpromoted, and the fixture checks that no grant files were created. All
processes and files are bounded to a disposable synthetic registry directory.
