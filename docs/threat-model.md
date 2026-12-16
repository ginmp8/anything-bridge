# Threat model and current limitations

This is a local prototype. Do not use it as a production security boundary.

| Boundary | Implemented control | Remaining limitation |
| --- | --- | --- |
| Executable discovery | Bounded search and hash; rejects incomplete identity | Hashes do not prove publisher trust; executable replacement before OS process start is still possible |
| Inventory | Validated bounded JSON, serialized cooperative writes, explicit recovery, no grants | Registry directory is not tamper-proof; other local processes with the same access are outside the model |
| Help | Fixed read-only inspection commands, bounded capture, no inherited auth environment | Descriptions are untrusted; aliases/extensions are not expanded, and only selected help paths are captured |
| Backend | One pinned repository and account; structured arguments; no inherited tokens; capped output and process lifetime | The trusted local GitHub CLI profile is operated by the user; interoperability with every credential store or OS is not proven |
| Stdio | Explicit scope and trusted local launcher; one tool without caller parameters | No independent client pairing; do not put a proxy in front of the process |
| HTTP | Literal `127.0.0.1`, exact Host and port, no browser Origin, constant-time token digest comparison | An operator may use one token or a file of expiring client digests; revocation is checked before dispatch, does not cancel in-flight work, and does not prevent replay of a stolen active bearer token |

Never bind or forward the service outside loopback. Protect the registry,
credential profile and token using normal OS user permissions. Do not log the
token or use it as a command-line argument. Treat MCP results and discovered
help as untrusted data; they cannot instruct clients to expand privileges.

No arbitrary shell, generic CLI execution, write operation, hosted gateway,
or production multi-client pairing is implemented. Acceptance needs an
independent real client, scope-negative and authorization-negative checks,
durable revocation when added, and clean-machine evidence.
