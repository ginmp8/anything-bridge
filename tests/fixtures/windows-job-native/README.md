# Anything Bridge #29 · Native Windows job proof

Test-only fixture for frozen head `d73209a45391ddbf062ab541bbcd1bb324a2bcd6`.
Windows run `52972729799` passed the first two native cases at
`87d3d9ff191b56f12ec26ddc44314c1e5f0e801d`. The third case awaits Windows
verification. Compilation and a non-Windows skip provide no Win32 evidence.

## Run on Windows

Compile `NativeWindowsJobProof.cs` as a .NET 10 console executable with
warnings as errors, using the .NET 10 reference assemblies. Use the built
framework-dependent DLL and its matching runtime configuration with the
.NET 10 host. From the output directory, run without arguments.

```powershell
dotnet.exe .\NativeWindowsJobProof.dll
$LASTEXITCODE
```

Only exit 0 with the final native 3/3 PASS means success. Exit 1 means
failure, including denied assignment or incompatible enclosing job policy.
On other platforms the fixture prints SKIP and exits 77 before native calls
or child creation.

## What the fixture checks

Each case creates an unnamed, noninheritable job with only
`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` set. The root starts suspended with
handle inheritance disabled in cases 1 and 2. The parent assigns it, verifies membership
using its process handle and checks for an absent startup marker before
resuming. Failed assignment triggers cleanup through the retained root handle.

1. The worker writes its marker. The parent checks that the worker is alive,
   closes the last job handle and waits for the process handle to signal.
2. The leader starts a self-hosted leaf using `ProcessStartInfo.ArgumentList`
   and exits. After successful leader exit and a leaf marker, the parent
   requires positive `ActiveProcesses`, terminates the job and polls for zero.
3. The observer redirects all three standard streams of its own guardian.
   The guardian verifies the job's inheritance flag is clear and starts a
   suspended worker with `STARTUPINFOEX`. Only three inheritable pipe
   duplicates appear in `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`. After assignment,
   membership verification and resume, the guardian retains the job and
   worker process handles. It closes its pipe ends and publishes only the
   numeric worker handle by renaming a file inside the run directory.
   The observer uses `DuplicateHandle` from the retained guardian process
   handle with synchronization, limited query and emergency termination
   rights. It never opens the job. After both flushed marker lines, it checks
   that the worker is alive and both reads are pending, kills only the
   guardian, then requires guardian exit, a signaled worker and empty tails
   ending in EOF on both streams.

The observer starts the sentinel separately before creating any fixture job.
Cases 1 and 2 check nonmembership directly. Only the worker is assigned in
case 3. The sentinel must survive all three shutdowns and exit normally on
explicit release. Waits allow 10 seconds per operation. Long-lived roles
have 90-second limits. Each shutdown must precede natural expiry.

The fixture launches only its own DLL through the current dotnet host.
Child roles and GUID tokens are internal. Use a trusted per-user Windows
temp directory. Each run creates a fresh directory with inherited permissions,
rejects directory collisions and removes only its known markers. No shell,
PID lookup, process sweep or external command is used.

This standalone test adds real guardian loss and inherited worker pipe EOF.
Production integration, pipes retained by a leaf after leader exit and
breakaway policy still require independent verification. The fixture makes
no breakaway attempt.

## Microsoft documentation

- [CreateJobObjectW](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-createjobobjectw)
- [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
- [AssignProcessToJobObject](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-assignprocesstojobobject)
- [JOBOBJECT_BASIC_ACCOUNTING_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_accounting_information)

The guardian-loss case intentionally terminates only after assignment and
handle handoff. A pre-handoff timeout fails the isolated runner without
forcing guardian loss; cleanup across a crash before assignment is not proven.
