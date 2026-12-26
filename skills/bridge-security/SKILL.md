---
name: bridge-security
description: Review Anything Bridge's inventory, registration, scope, grants, credential handling, and denial boundaries. Use before authorizing a persistent change, live read, MCP launch, or security claim.
---

# Bridge security

## Activation and non-use

Use before any operation that persists inventory/catalog/grants, runs an inspected executable, accesses a live account, or starts a bridge server. Read this skill's [offline contract](references/contract.md) and the canonical [threat model](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/threat-model.md). Stop when the requested capability is outside the fixed typed adapters or exact authorized scope. This skill does not create authorization, credentials, or an OS sandbox.

## Trust and authorization checks

- Separate passive discovery/schema output from persistent inventory; `register gh` is a write. Schema registration with `--reviewed` is explicit persistence but remains inventory-only.
- Separate catalog registration, enablement, client grant, and execution. Registration starts disabled. A generated descriptor or catalog entry alone grants nothing; a grant binds an exact client, integration generation, and scope fingerprint.
- For a live GH metadata read, require authorization for the exact GitHub.com account, owner, repository, and pinned executable. Do not accept scope, identity, or executable overrides from a remote MCP caller.
- Generated stdio requires a trusted local launcher. Its environment token is process-only, while the protected grant file stores a digest. Do not put secrets in argv, skill text, logs, screenshots, examples, or test artifacts.
- Do not proxy stdio or expose loopback listeners to other interfaces. Reject arbitrary shell fallback, caller-supplied argv, unreviewed schema paths, resource overrides, and scope widening.
- On missing, stale, disabled, mismatched, expired, revoked, unsupported-platform, or unavailable-runtime state: stop and report the observed denial/prerequisite. Never retry with broader authority.

Inventory hashes and local grant files are not publisher trust, tamper-proof audit anchors, or atomic OS-start barriers. Stdio does not authenticate a remote client. Consult the [offline contract](references/contract.md) and canonical [catalog and grant binding](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/scoped-gateway-catalog.md), [generated stdio limits](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/generated-mcp-stdio.md), and [residual risks](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/threat-model.md) before stating security properties.

## Versions and supported surface

Portable inventory manifest is version 3; scoped catalog and scoped grants are version 1; generated descriptors are version 1. Fixed generated mode supports typed GH metadata, standard Windows or Debian/Linux .NET SDK inventory, and reviewed Git first-parent history. For reviewed OpenAPI, review and grant must be separate; validate a literal IPv4 loopback origin, source hash, expiry, response allowlist and no auth/redirect/proxy. MCP reference import is non-authorizing: exact v2 manifests may be planning candidates, while v1 remains inventory-only. Both require a separate owner-private per-client grant bound to exact manifest bytes, tool, schema and expiry; require a trusted exact loopback endpoint and report that identity is self-reported, not process-authenticated. Planning does not check the grant or current remote metadata; dispatch revalidates both under the runtime contract. Neither protected-file scheme is an atomic OS authorization barrier or tamper-proof audit anchor. These versions describe formats, not production readiness. See the [offline contract](references/contract.md), with canonical [OpenAPI](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-openapi.md) and [MCP reference](https://github.com/ginmp8/anything-bridge/blob/feat/anything-bridge-delivery/docs/reviewed-mcp-reference.md) details.
