# Anything Bridge #29 · Native Windows job proof

Test-only fixture for frozen head `d73209a45391ddbf062ab541bbcd1bb324a2bcd6`.
The previous managed oracle's 8/8 covers fake call ordering only.
**No Windows result has been recorded.** Compilation and a non-Windows skip
provide no evidence of Win32 behavior.

## Run on Windows

Compile `NativeWindowsJobProof.cs` as a .NET 10 console executable with
warnings as errors, using the .NET 10 reference assemblies. Use the built
framework-dependent DLL and its matching runtime configuration with the
.NET 10 host. From the output directory, run without arguments.

```powershell
dotnet.exe .\NativeWindowsJobProof.dll
$LASTEXITCODE
```

Only exit 0 with the final native 2/2 PASS means success. Exit 1 means
failure, including denied assignment or incompatible enclosing job policy.
On other platforms the fixture prints SKIP and exits 77 before native calls
or child creation.

## What the fixture checks

Each case creates an unnamed, noninheritable job with only
`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` set. The root starts suspended with
handle inheritance disabled. The parent assigns it, verifies membership
using its process handle and checks for an absent startup marker before
resuming. Failed assignment triggers cleanup through the retained root handle.

1. The worker writes its marker. The parent checks that the worker is alive,
   closes the last job handle and waits for the process handle to signal.
2. The leader starts a self-hosted leaf using `ProcessStartInfo.ArgumentList`
   and exits. After successful leader exit and a leaf marker, the parent
   requires positive `ActiveProcesses`, terminates the job and polls for zero.

A separate sentinel must be outside both test jobs and remain alive through
both shutdowns. A release marker lets it exit normally. Waits allow 10 seconds
per operation. Worker, leaf and sentinel have 90-second lifetime limits.
Each case must finish within 90 seconds of resume to exclude natural expiry.

The fixture launches only its own DLL through the current dotnet host.
Child roles and GUID tokens are internal. Use a trusted per-user Windows
temp directory. Each run creates a fresh directory with inherited permissions,
rejects directory collisions and removes only its known markers. No shell,
PID lookup, process sweep or external command is used.

This exercises explicit handle closure and job termination in a standalone
fixture. It does not test the production bridge, an actual guardian crash,
live breakaway attempts or inherited pipes.

## Microsoft documentation

- [CreateJobObjectW](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-createjobobjectw)
- [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
- [AssignProcessToJobObject](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-assignprocesstojobobject)
- [JOBOBJECT_BASIC_ACCOUNTING_INFORMATION](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_accounting_information)
