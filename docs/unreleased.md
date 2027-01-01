# Unreleased implementation notes

These are source checkpoints for [PR #29](https://github.com/ginmp8/anything-bridge/pull/29), not a release announcement or a supported-version promise. See the [acceptance matrix](acceptance-matrix.md) for revision-pinned evidence, negative cases, and limitations.

## Reviewed capabilities

The exact source checkpoint `df28ef16fce854a04e3746d03f15b74655307829` adds a
test-only retry for Windows sharing/lock violations when fixture readiness
markers are read. Its PR and push CI receipts each passed 7/7 on the first
attempt; this stabilizes the fixture workflow and does not change product
process containment. The scoped offline inventory help and Linux package
witness are recorded with their limits in the [acceptance matrix](acceptance-matrix.md).

- [Discovery and schema inventory](command-schema-inventory.md): bounded passive discovery, explicit reviewed help capture, no authorization from inventory.
- [Registry](registry-manifests.md) and [scoped gateway](scoped-gateway-catalog.md): separate metadata-only v3 inventory and typed disabled-on-registration catalog, exact per-client grants, dynamic visibility and revocation checks.
- [Generated MCP](generated-mcp-stdio.md), [reviewed Skill generator](reviewed-skill-generator.md), and [planning](capability-planning.md): closed known adapters and exact metadata, no authority created by rendering or planning.
- [Reviewed OpenAPI](reviewed-openapi.md), [local MCP reference](reviewed-mcp-reference.md), and [notification metadata](notification-adapter.md): distinct constrained operation contracts.
- [Runtime receipts](execution-receipts.md): optional keyed dispatch and interruption handling, no automatic replay or inferred external outcome.
- [Package verification](../.github/packaging.md): native self-contained artifacts, checksums and unsigned SBOM subset with independent consumers; explicit passive Linux x64 recheck of an existing private stage against its original bounded artifact inputs.
- [Git status](git-status-inventory.md) and [Git log](git-log-inventory.md): bounded offline status and commit-log captures without invoking Git.
- [.NET runtime and package inventories](../README.md#offline-adapter-inventories): supplied captures only; no project execution or restore.
- [Reviewed command schema inventory](command-schema-inventory.md): passive comparison of reviewed captures; reviewed OpenAPI query enum support retains the closed operation scope.
- [Skill host acceptance](skill-host-acceptance.md): revision-pinned activation and negative controls; not universal automatic selection or live pairing.

## Outstanding release boundaries

No release or clean-machine pairing is certified by these notes. Separate live client and setup/removal evidence, stronger process containment after leader exit, authenticated reference identity, isolated project builds and tests, and signed distribution remain open. No capability authorizes arbitrary commands or writes. Keep real credentials and private repository data out of examples and support reports; follow the [security policy](../SECURITY.md).
