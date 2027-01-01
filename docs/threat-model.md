# Threat model and current limitations

This is a local prototype. Do not use it as a production security boundary.

| Boundary | Implemented control | Remaining limitation |
| --- | --- | --- |
| Executable discovery | At most 128 absolute PATH entries, 256 path components and 128 MiB per file; cooperative 10-second deadline with cancellable bounded hashing; resolves link and junction components and rejects Windows network/device paths; metadata backend revalidates before the final grant/start handoff | Synchronous filesystem metadata calls may stall beyond the cooperative deadline; hashes do not prove publisher trust or bind a verified file handle atomically to process launch; executable replacement before OS process start is still possible |
| Inventory | Strict bounded version 1/2 JSON, exact unique fields, serialized staged writes, normalized or exact-byte backup recovery, no grants; metadata preflight propagates request cancellation through reads | Registry directory is not tamper-proof; validated historical bytes and fingerprint are not publisher trust, grant state, a rollback anchor or crash-proof journal; other local processes with the same access are outside the model |
| Help | Version and `--help` only; cooperative 60-second total budget, 10-second per-process timeout, 64 Ki-character cap per output stream, 128 entries, depth 8, fresh fingerprint validation before every start, no inherited auth environment | Descriptions are untrusted; aliases, extensions, plugins, and unknown command sections are not expanded; versions outside tested fixtures may need review |
| Backend | One pinned repository and account; structured arguments; no inherited tokens; capped output and process lifetime; final profile/identity and cancellation checks | The trusted local GitHub CLI profile is operated by the user; profile and executable checks cannot prevent a local pathname/content race; interoperability with every credential store or OS is not proven |
| Scoped gateway catalog/policy | Separate bounded typed catalog and digest grants bound to an exact ID, generation and configuration fingerprint; fresh snapshots on policy use, explicit registration starts disabled | Operator files are not a cross-file transaction or tamper-proof audit/rollback anchor; catalog listing is not execution authority; final scoped check and subsequent typed adapter preflight are not atomic with external file replacement |
| Stdio | Legacy explicit scope and trusted local launcher; generated mode and reviewed MCP reference mode consume a separate per-client launcher credential, freshly check exact local grants, and expose one bounded typed tool | The launcher process environment and OS user remain trusted; local stdio is not remote pairing and must not be proxied |
| HTTP | Literal `127.0.0.1`, exact Host and port, no browser Origin, constant-time token digest comparison | An operator may use one token or a file of expiring client digests; revocation is checked before dispatch, does not cancel in-flight work, and does not prevent replay of a stolen active bearer token |
| MCP reference | Exact literal IPv4 loopback URI, owner-private manifest and per-client grant bound to exact manifest bytes/tool/schema/client/expiry; grant and manifest are rechecked before contact and call; same official SDK session revalidates identity/tool/read-only flag/schema; closed scalar values and bounded requests/results; no ambient credentials or content-text forwarding | Server identity and annotations remain self-reported; a same-identity local process can impersonate the reference; stdio is not client authentication; same-user grant/manifest tampering and check-to-call races are not prevented; read-only hints do not prove absence of side effects |

For the fixed repository metadata backend, the final active-profile and
executable fingerprint rechecks run outside the policy lock with a separate
cooperative 10-second validation budget. That budget and request cancellation
are checked again under the same in-memory lock that orders grant revocation
and synchronous process startup. If either has expired at the last token check,
the starter is not invoked; a revoked grant also does not start it.
An expired validation budget is reported as a timeout, not as observed
executable drift. The synchronous policy monitor and OS filesystem/process
operations are not guaranteed to be interruptible or hard-real-time; a stalled
monitor cannot be forced to return by this budget, but an expired validation
is rejected by the token check after the monitor becomes available.
Running-process timeout and output limits are unchanged.

The inspection path launches `gh version`, `gh help`, and bounded `--help`
requests for safe parsed paths. A new cooperative identity-validation budget
is used before each subprocess, including later help subprocesses after an
earlier capture succeeds. A changed or unavailable executable, expired
inspection budget or cancelled request aborts the review instead of returning
partial inventory. The metadata CLI/HTTP
preflight also propagates the caller token through registry reads, executable
inspection and active-profile reads before dispatch. These are cooperative
cancellation checks, not guarantees that every underlying filesystem call
returns immediately.

Every gh help inspection creates one fresh disposable directory under the OS
temporary root and uses it for all version/help working directories, `GH_CONFIG_DIR`,
`HOME`, and `XDG_CONFIG_HOME`; Windows also receives isolated `USERPROFILE`,
`APPDATA`, and `LOCALAPPDATA`. The process environment is cleared before these
fixed values are set. The inspector does not supply or copy the user's account,
credentials, configuration, aliases, or extensions. This is configuration
isolation, not a general subprocess filesystem sandbox. Cleanup targets only
the atomically allocated, private directory with its bounded ownership marker;
if ownership cannot be checked or bounded child cleanup fails, it must not
broaden removal. Captured help remains review-only and grants no authorization.

The final check narrows the check-to-launch window; it does not eliminate it.
The inspected stream is closed before the OS launches the executable by its
pathname. A same-user or privileged process may change the file, parent
directory, links or local `hosts.yml` after validation, and request cancellation
may arrive after the final token check. A matching SHA-256 is not a publisher
signature or proof of account ownership. The local profile is trusted operator
configuration, not an immutable authentication snapshot.

The official SDK Streamable HTTP fixture uses two independently created client
objects, separate synthetic bearer tokens, the production local HTTP server
and a synthetic grant file. The backend is inert; both credentials authorize
the same operator-pinned tool, not independent per-integration scopes. No
standalone event stream, remote interactive pairing, or live gh credential is
required. A revoked client's next request is denied by HTTP authentication,
not by cancellation of already-started work or a claim of stateful session
isolation.

Operator catalog mutations use a separate file and do not alter Registry or the
legacy HTTP grants. Only approved adapter kinds are recognized. Changing an
entry's scope or generation invalidates a previous binding; an explicitly
disabled entry cannot be authorized. The policy re-reads catalog and grant
snapshots before returning a candidate or reauthorizing a prior candidate.
Treat these as cooperative local operator files: no global tool disclosure,
arbitrary command authority, process execution, or guarantee against a
privileged editor racing or rolling back state follows from the catalog alone.
The separate opt-in scoped gateway uses dynamic SDK list/call handlers (no
static global tool collection), request-derived authenticated bearer digests,
exact reauthorization immediately before typed adapter dispatch, and verifies
actual executable pins at the adapter. The original single-tool endpoint is
unchanged. File revocation during later adapter preflight or after admission
is not atomic with execution. The scoped endpoint has an opt-in, separately initialized [receipt journal](execution-receipts.md); it is not the legacy mode or an external pairing protocol. Receipt state does not establish an external effect.

The generated stdio mode uses the same closed adapter contract for the
inventory-only generator and dynamic SDK handlers. The separate local
launcher credential is consumed into a digest and cleared from this process's
environment before adapter construction; it is never an argument, schema
field, generated artifact or reported diagnostic. The child adapters
construct their own scrubbed process environments. Disclosure to a privileged
same-user process that can read the launcher environment or memory is outside
the model; clearing an environment variable does not prove erasure of an
immutable managed string. List/call authorization reloads the exact scoped
binding; revocation observed at the final scoped check denies dispatch, not
an operation admitted before a later external file change. There is no
general CLI-to-shell execution, implicit grant, external pairing, or
receipt/replay guarantee from generation.

Never bind or forward the service outside loopback. Protect the registry,
credential profile and token using normal OS user permissions. Do not log the
token or use it as a command-line argument. Treat MCP results and discovered
help as untrusted data; they cannot instruct clients to expand privileges.

No arbitrary shell, generic CLI execution, write operation, hosted gateway,
or production multi-client pairing is implemented. Acceptance needs an
independent real client, scope-negative and authorization-negative checks,
durable revocation when added, and clean-machine evidence.
