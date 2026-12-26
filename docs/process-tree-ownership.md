# Process descendant ownership after leader exit

At `b4329bf`, the reviewed CLI runners use `Process.Start` with their existing
fixed executable and argument vector. `ProcessTreeStopper.WaitForCompletionAsync`
keeps cancellation and output faults bounded. `TryKill` asks
`Process.Kill(entireProcessTree: true)` to stop a tree only while its root is
still alive. The managed `Process` handle does not retain an OS-owned handle for
that root's former descendants after the root exits.

The usual focused process checks cover cancellation while the leader is alive,
bounded return after the leader exits, and a successful control invocation.
They do not claim descendant containment after leader exit.

## Focused reproduction

After restoring the locked dependencies, this command runs the file-fixture
regression and is expected to fail at the descendant termination receipt on the
current implementation:

```sh
ABRIDGE_RUN_POST_EXIT_DESCENDANT_REGRESSION=1 dotnet run \
  --project tests/AnythingBridge.Tests --configuration Release --no-restore -- \
  --process-tree-tests-only
```

The opt-in fixture launches only the pinned .NET host and this test assembly.
Separate `parent.ready` and `child.ready` files establish fixture readiness.
After the runner returns from cancellation, the child can write
`child.survived-after-return`; the test writes `child.terminated` only after its
independent process-exit observation. The leader is confirmed exited before
cancellation. The default fixture still covers a live leader, and the same
runner's harmless control invocation still runs. The opt-in mode skips the
separate named-pipe fixture so the regression works where local socket creation
is unavailable. Fixture release and lifetime bounds remain active on failure.

## Ownership boundary

The current managed process API has no portable durable process-tree ownership
handle. Process-name searches are unrelated to the launched root. Searching for
processes by parent PID loses its original ownership relationship when the
leader exits and can encounter a reused PID.

Windows Job Objects can hold descendant membership, but safe assignment needs
the process created suspended, assigned to the job, then resumed. The current
`Process.Start` path exposes no creation-time job assignment; assigning after
start leaves a race in which the target can create children first.

Unix process groups can outlive their leader, but group IDs are reusable and a
descendant can move to another group or session. Signalling a stored group ID
after its group disappears can reach a later unrelated group. Linux cgroup v2
provides stronger membership and group kill operations when writable delegation
exists, but delegation is not universal and moving a process after `Start`
leaves the same child-creation race. A pidfd pins one process identity; it does
not own that process's descendants.

A safe implementation therefore needs platform-specific ownership established
before the admitted executable can create descendants, plus a bounded teardown
path and tests for each supported host. The current `Process.Start` runners do
not provide that boundary. No PID scan, process-group signal, new privilege, or
permission-policy change is used to approximate it here.
