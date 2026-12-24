# Internal execution receipts

This is an internal building block for conservative interruption recovery (roadmap
issue #27). It is not an HTTP integration or a new public command.

## Contract

- The trusted caller supplies a non-empty opaque operation ID and a non-empty
  opaque identifier for the already-authorized client. An operation ID is not an
  authorization credential. The caller must authenticate and authorize the
  operation independently; this component makes no grant decision.
- Initialize a new journal explicitly. Opening an existing journal must not
  silently initialize, repair, or replace missing or invalid storage.
- Admission persists and flushes a pending receipt before returning success to
  the caller. The caller must not dispatch unless admission succeeds.
- Finishing transitions only the same client's pending operation to a terminal
  receipt. Admission of the same operation is denied even after completion.
- Reopening an exclusive session marks surviving pending receipts interrupted
  before admitting any work. Interrupted means the outcome is unknown, not that
  the external action definitely did not happen. No pending or interrupted
  execution is replayed automatically.
- A different client must not read or change another client's receipt. The
  journal stores only opaque identifiers and state, not request parameters,
  credentials, captured output, or error text.
- Bounds and storage failure are denial conditions, not reasons to discard
  existing receipts. The first version has no compaction or automatic repair.

## Trust and durability boundaries

Use only a local directory provisioned and controlled by the operator, with
appropriate owner-only access controls. Unix requires mode 0700 on the directory
and 0600 on the journal; the future Windows caller must provision and verify an
appropriate private ACL. The exclusive file handle is held for
the journal's lifetime. Do not share the journal over a network or synchronize it
with a cloud-drive service. The format checks record sequences and hashes and detects partial records.
Without an independent trusted anchor it cannot detect a rollback to an earlier
valid complete-record prefix. It cannot protect against a malicious administrator or another process
with authorized write access to the same directory. File flushing and recovery
from process exit are not a guarantee of directory-entry persistence across
power loss or storage failure.

The stateless HTTP transport currently has no trusted stable per-operation
identity for retries. JSON-RPC request IDs may be reused and are not persistent
idempotency keys. The receipt primitive is therefore not wired into the HTTP
handler yet. Integrating it requires a stable opaque operation identity, the
verified client identity, storage provisioning, and admission/terminal ordering
at the actual dispatch boundary. Do not claim duplicate prevention for arbitrary
new IDs or end-to-end exactly-once effects. This work does not change the
existing HTTP tool inventory, grants, command policy, or executable selection.

## Verification recipe

Run the existing Release test harness on the exact reviewed revision:

```sh
dotnet restore AnythingBridge.slnx --locked-mode
dotnet build AnythingBridge.slnx --no-restore --configuration Release
dotnet run --project tests/AnythingBridge.Tests --no-build --configuration Release
```

The inert fixture uses separate test processes and a disposable journal. It is
intended to check persisted interrupted/completed receipts, client isolation,
duplicate denial for the same operation, and a distinct operation's admission.
The actual CI run and test results must be recorded separately. This recipe
does not demonstrate a live GitHub CLI request, real HTTP client restart, or real
Windows pairing.
