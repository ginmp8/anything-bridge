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
- Registration and imported manifests do not grant permission to execute. The registry is local data and is not tamper-proof against other processes with the same user access.
- Help inspection runs version and bounded `--help` requests for parsed built-in command paths. Its output is untrusted review material. It does not authorize discovered commands.
- The only live backend operation is read-only GitHub repository metadata for the exact repository and account configured by the local operator. It uses a fixed `gh repo view` argument list. The server does not accept repository selection in a tool call.
- The local GitHub CLI profile belongs to the operator. Stdio relies on a trusted local launcher and does not authenticate a remote client.
- HTTP binds to literal `127.0.0.1`, accepts only the configured host and port, rejects browser Origin headers, and requires a bearer token or operator-managed client digests. These credentials grant the same fixed repository scope. Revocation blocks later dispatch but does not cancel a request already running. A stolen active bearer token can be replayed.
- The offline OpenAPI and .NET SDK inventories parse supplied standard input. They do not execute commands, call APIs, publish MCP tools, or grant authority.

There is no arbitrary shell or generic CLI execution, GitHub write operation, hosted gateway, or interactive pairing protocol. Command discovery is bounded and review-only; aliases and extensions are skipped. Per-resource grants are not implemented. Operator-managed expiring HTTP client credentials all use the one repository scope configured at server launch. See the [acceptance evidence](docs/acceptance-matrix.md) for the difference between fixture CI, packaged executable smoke, and live Windows checks.

## Handling secrets

Do not send tokens or credentials to maintainers. Keep HTTP tokens out of source control, command-line arguments, logs, and examples. If an accidental disclosure is suspected, use the issuer's credential controls to revoke or replace the exposed credential before sharing further diagnostics.
