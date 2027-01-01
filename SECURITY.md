# Security policy

Anything Bridge is an early prototype and is not a production security boundary. This policy describes the source at the revision under review. The repository does not publish a supported-version list, a security mailbox, a named security team, or a response-time commitment.

## Reporting a security concern

Check the repository's **Security** tab for GitHub's **Report a vulnerability** option. If that private reporting form is available, use it and keep the discussion there.

If the private form is not available, open a public issue that asks the maintainers for a private reporting route. Include no technical details, credentials, logs, or reproduction steps in that issue. Share sensitive details only after a private route is established. Do not put them in a public issue, pull request, chat, or commit.

A report is most useful when it identifies the affected commit, the relevant command or component, the observed impact, and a short, sanitized account of the conditions. A local or fixture-based explanation is sufficient. Do not use a live target or real credentials to demonstrate a concern. Redact tokens, account identifiers, private paths, and other data that could expose a user.

Maintainers should acknowledge private reports, confirm the affected revision and scope, keep technical details private during triage, and coordinate remediation and disclosure with the reporter. No response time is guaranteed. Do not assume that an issue is fixed, a release exists, or a version is supported until the repository publishes that information.

## Current security boundaries

The current operation and transport controls are described in the [threat model](docs/threat-model.md) and [architecture](docs/architecture.md). The important boundaries are:

- GitHub CLI discovery is bounded and records a SHA-256 fingerprint as local inventory. The hash does not prove publisher identity. A filesystem race remains between fingerprint verification and process start.
- The fixed .NET host pin compares the executable's SHA-256 before use. Linux regular-file identity checks include device, inode, type, and length but not change timestamps; a same-size in-place rewrite is rejected by the expected hash comparison. Fingerprint validation still cannot make process launch atomic.
- Registration and imported manifests do not grant permission to execute. The registry is local data and is not tamper-proof against other processes with the same user access.
- Help inspection runs version and bounded `--help` requests for parsed built-in command paths. Its output is untrusted review material. It does not authorize discovered commands.
- The legacy backend performs only fixed `gh repo view` for the exact operator-configured repository and account. Separate reviewed adapters use closed typed inputs and targets, including fixed local Git and .NET metadata, local OpenAPI GET, notification metadata, and one reviewed loopback MCP reference. They are not arbitrary command or endpoint execution.
- The local GitHub CLI profile belongs to the operator. Stdio relies on a trusted local launcher and does not authenticate a remote client. Generated and reference stdio also require a separate exact local client credential/grant.
- HTTP binds to literal `127.0.0.1`, checks Host/port, rejects browser Origin headers, and requires operator-managed bearer credentials. Legacy credentials share the one fixed repository scope; the opt-in [scoped gateway](docs/scoped-gateway-catalog.md) instead requires exact per-client integration ID, generation, and scope fingerprint bindings and reauthorizes before dispatch. Revocation does not guarantee cancellation of admitted work. A stolen active bearer token can be replayed.
- The offline OpenAPI and .NET SDK inventories parse supplied standard input. They do not execute commands, call APIs, publish MCP tools, or grant authority.

There is no arbitrary shell or generic CLI execution, GitHub write operation, hosted gateway, or interactive pairing protocol. Command discovery remains bounded and review-only; aliases and extensions are skipped. Scoped grants are exact operator-managed bindings, not arbitrary resource authority. The [receipt journal](docs/execution-receipts.md) prevents duplicate keyed dispatch after restart but does not prove external effects or authenticate the reference server. See the [acceptance evidence](docs/acceptance-matrix.md) for the differences between fixtures, packaged smoke, and real-runtime checks.

## Handling secrets

Do not send tokens or credentials to maintainers. Keep HTTP tokens out of source control, command-line arguments, logs, and examples. If an accidental disclosure is suspected, use the issuer's credential controls to revoke or replace the exposed credential before sharing further diagnostics.
