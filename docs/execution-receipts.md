# Opt-in HTTP execution receipts

This implements conservative interruption recovery for authenticated loopback
HTTP tool calls (roadmap issue #27), including the opt-in scoped multi-integration
gateway described in [the scoped gateway contract](scoped-gateway-catalog.md).
It does not expose another command executor or grant permission to execute anything.

## Operator setup

Choose an absolute, local, operator-controlled directory. Its parent must already
exist and must not traverse symlinks/reparse points. Initialize once with:

```text
anything init-http-receipts <absolute-directory> --confirm
anything init-scoped-http-receipts <separate-absolute-directory> --confirm
```

Each command creates a new receipt journal of its own mode only; it must not overwrite existing
storage. Before starting the existing `serve-http` command, the operator can set
`ANYTHING_BRIDGE_HTTP_RECEIPT_DIRECTORY` to that directory. Startup opens existing
state exclusively, checks storage and permissions, and durably marks surviving
pending operations interrupted. Missing, invalid, inaccessible or locked state
must fail closed; starting the service must not recreate it.

On Linux, Windows, and supported macOS X64/ARM64 hosts, an operator can inspect aggregate capacity without opening the recovery
path:

```text
anything http-receipt-status <absolute-directory>
anything scoped-http-receipt-status <absolute-directory>
```

The command takes an exclusive read-only handle compatible with the journal writer,
validates the existing protected journal, and returns schema-versioned JSON counts
only (`mode`, `capacity`, `occupied`, `remaining`, `pending`, `completed`, and
`interrupted`). It does not mark pending receipts interrupted. A missing journal,
wrong mode, malformed journal, active writer, or unsupported platform fails closed.
Inspection is supported on Linux, Windows, and macOS X64/ARM64; other platforms and macOS architectures return an explicit unsupported-platform error. Unix inspection requires exact 0700 directory and 0600 journal modes. Those mode bits do not prove every ACL property, and inspection does not relax or rewrite existing permissions. The macOS reader uses the existing no-follow regular-file identity helper and a nonblocking exclusive `flock` (`LOCK_EX | LOCK_NB`, Darwin values 2 | 4) on the same descriptor it parses; if the native API is unavailable, it fails closed. `flock` uses an integer descriptor and operation argument. This Debian worktree has no Darwin SDK headers, so hosted macOS execution is the native ABI and writer-compatibility check. Windows requires a local fixed drive, the existing
owner-only directory and file ACLs, and a regular disk file opened without sharing; the file ACL and identity are also checked on the locked handle.
Counts do not establish whether an external
effect occurred. No receipt identifiers, client identifiers, paths, contents, or
credentials are returned.

For legacy `serve-http`, unset the environment variable to retain existing
unkeyed behavior. Scoped receipts remain disabled by default and its operation
header receives HTTP 400. Enable them only with
`serve-http-scoped ... --receipt-directory <absolute-initialized-directory> --confirm`.
The scoped endpoint never reads the legacy receipt environment variable. An
operator must deliberately initialize a separate directory with `init-scoped-http-receipts`. The scoped filename and header marker are distinct from legacy state; opening a directory containing the other mode fails closed. Select the same local directory across
restarts; do not delete or replace it to clear an interrupted receipt.

## Client contract

- Authenticate exactly as before. On a POST invoking the fixed metadata tool,
  optionally include exactly one `Anything-Bridge-Operation-Id` HTTP header with
  a nonempty GUID in 32-hex-digit "N" format (lowercase for the scoped endpoint; upper or lower case for legacy). Generate a fresh high-entropy ID for
  each new intended operation and reuse that ID only when referring to that same
  operation. JSON-RPC request IDs are not persistent operation keys; they may
  be reused independent of the receipt key.
- Requests without the header retain the legacy contract and do not get receipt
  protection, even when the journal is configured. A malformed, repeated, empty
  or inappropriate method header is rejected (HTTP 400 after authentication).
  Requesting receipt protection without a journal is rejected (HTTP 503 for legacy, HTTP 400 for scoped), not
  silently downgraded.
- The legacy server derives an opaque, deterministic client identifier from the
  authenticated credential with a domain-separated hash. The scoped server
  derives a separate opaque binding from the credential and exact scoped
  integration identity using a different domain. No caller-provided client ID
  is authority. The token or token digest itself is not recorded.
  Equivalent hex encodings of the same token identify the same credential;
  rotating a credential changes the pseudonym. The operation key is globally
  reserved in the journal, including after rotation.
- The scoped tool rechecks current authorization and the exact integration ID,
  kind, generation and scope fingerprint before durably admitting the receipt.
  It holds the existing backend slot before admission. After durable begin, it
  reauthorizes the exact scope and checks cancellation immediately before
  dispatch; revocation, expiry, disablement or scope change observed there marks
  the receipt interrupted and launches nothing. Duplicate operation IDs (whether
  completed, pending, interrupted or belonging to another authenticated
  credential) get the same existing generic denied/failed tool result without
  redispatch when admitted to the tool. Existing per-client and overall POST
  limits and the backend busy gate still apply first. Pre-admission denials (such
  as invalid tool arguments or a busy executor) do not consume a key; only an
  admitted authenticated tool dispatch creates a receipt. No receipt contents,
  status lookup or saved result is exposed.
- Completion is persisted before returning success. An unsuccessful or
  interrupted operation is not replayed, and a failing journal write cannot
  result in a successful keyed response. After restart a previously pending
  operation is interrupted, meaning its external outcome may be unknown.
  If a keyed response is ambiguous, do not retry with a fresh ID or fall back
  to an unkeyed request: either action can dispatch another operation. Keep the
  original ID for duplicate denial and resolve the external outcome separately.

## Boundaries

The journal holds an exclusive handle on a local file throughout the service's
lifetime. It stores opaque client and operation identifiers and states, not
credentials, command parameters, captured stdout/stderr or result bodies. The
existing command, executable identity, grants, loopback/Host/Origin validation,
concurrency bounds and public MCP tool inventory remain unchanged.

Use private operator-owned local storage. Unix requires mode 0700 on the directory
and 0600 on the journal; Windows requires a protected owner-only ACL for both.
Do not place the journal on a network or cloud-synchronized filesystem. The
current maximum is 64 distinct operations with terminal record space reserved.
At capacity new keyed attempts receive a generic MCP denial, as do journal
errors discovered during a tool invocation. There is no automatic compaction,
deletion, reset or repair. Existing unkeyed calls remain outside this protection.

Pilot guarantee is bounded to one initialized journal and one operation ID:
after durable admission, that ID cannot be admitted again, including after
restart, while completed and interrupted records remain in the 64-key lifetime
capacity. A pending receipt recovered after process restart is marked
interrupted; the effect may have happened, the result is not stored, and the
service cannot determine the outcome. This does not guarantee exactly-once
external effects, power-loss durability, rollback resistance, or capacity beyond
64 IDs. Operators must stop keyed use at capacity. A separately initialized journal
requires an explicit operational change to a distinct operation domain; it is
not recovery of prior keys and must never be used to retry ambiguous operations.

The format detects partial records and checks sequences and hashes. Without an
independent trusted anchor it cannot detect rollback to a valid earlier
complete-record prefix, or malicious modification by an administrator or process
with authorized access to the directory. File flushing and process-restart
recovery do not prove storage persistence across power loss. This is
at-most-once *admission for an operation ID*, not end-to-end exactly-once effects.

Issue #27 scoped crash-after-effect fixture is implemented in the candidate
revision described above. It has not been compiled or executed in this work
session; treat the fixture description as intended coverage until the root runs
the test suite and records the observed result.
If an external side effect succeeds just before process loss, its receipt may
be interrupted and the result unknown; no automatic replay is attempted.

## Verification recipe

Run the Release suite on the exact revision:

```sh
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

Separate inert test processes exercise the legacy receipt primitive and legacy
loopback HTTP dispatch path. Scoped saturation is exercised through its own
initialized scoped journal, two independently authorized synthetic clients,
and the production scoped endpoint with an inert dispatcher; it checks all 64
admissions, exact persisted record count and states, pre-admission denial,
duplicate denial, and denial at capacity after reopen. The scoped integration
fixture also launches an independently owned child using the production scoped
endpoint on a port-zero loopback listener. Its inert dispatcher writes a
`CreateNew` durable effect marker after receipt admission, then holds before
returning. The parent makes one official SDK call with an explicit operation ID,
waits for the marker, kills only that retained child handle, reopens the same
scoped journal, checks pending-to-interrupted recovery, and verifies denial for
both authorized synthetic clients without redispatch. A fresh authorized key is
the positive control. The grant-rotation fixture uses a synthetic grant
file with the same logical client ID and replaced credential, verifying old-key
rejection, distinct persisted principals, bounded receipt consumption and legacy
compatibility. A separate cancellation fixture runs the production repository
metadata dispatcher and gh backend with an inert, hash-pinned gh identity;
the test-only process-start seam substitutes the pinned .NET test host, never
the actual GitHub CLI. Private readiness signals and endpoint closure test
parent/descendant interruption and an isolated positive control, not arbitrary
OS process reaping. Additional bounded fixtures exercise the current zero-wait
backend gate, per-credential HTTP admission and the real grant-file recheck
when a second client's opening authorization is held at a private test barrier
during another execution. This is not a persistent backend execution queue.
The deadline fixture keeps an inert parent and descendant live until the
production gh backend's own fixed deadline yields a timed-out result; it
checks endpoint closure, generic failure without partial output, and recovery.
Separate standard-output and standard-error cases hold an inert process at the
existing 256 Ki-character limit, test concurrent busy denial, exceed the cap
and verify output-limit failure, interruption receipts and positive controls
using previously unadmitted keys. No live GitHub account, credentials or external
network are used. Record actual CI outcomes separately; the recipe alone is not evidence
of a passing test. Real authenticated GitHub CLI execution, Windows pairing,
and unrelated runtime restart paths remain separate acceptance work.
