#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class NativeWindowsJobProof
{
    const int TimeoutMs = 10_000;
    const int LifetimeMs = 90_000;
    const uint Suspended = 4, KillOnClose = 0x2000, WaitTimeout = 258;
    const int BasicAccounting = 1, ExtendedLimits = 9;
    const uint Inherit = 1, SameAccess = 2, UseStdHandles = 0x100, ExtendedStartup = 0x80000;
    const uint Synchronize = 0x100000, QueryLimited = 0x1000, Terminate = 1;
    const uint HandleList = 0x20002;
    const string OutLine = "pipe-worker stdout", ErrLine = "pipe-worker stderr";
    const string Kernel = "kernel32.dll";
    static string Host => Environment.ProcessPath ?? throw new InvalidOperationException("Missing host");
    static string Dll => typeof(NativeWindowsJobProof).Assembly.Location;

    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP: Windows required for native job tests (77)");
            return 77;
        }
        try
        {
            Require(Path.IsPathFullyQualified(Host) &&
                    string.Equals(Path.GetFileName(Host), "dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                    Path.IsPathFullyQualified(Dll), "Run the built DLL with dotnet.exe");
            if (args.Length != 0)
                return Child(args);

            var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "AB29-" + Guid.NewGuid().ToString("N")));
            Check(CreateDirectoryW(dir.FullName, 0), "Create private marker directory");
            try { Run(dir); }
            finally
            {
                foreach (string name in new[] { "worker", "leader", "leaf", "sentinel", "release",
                                               "pipe-worker", "pending", "ready", "abort" })
                    File.Delete(Path.Combine(dir.FullName, name));
                dir.Delete();
            }
            Console.WriteLine("PASS: 3/3 native Windows job cases and sentinel");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: Windows job proof: " + ex.Message);
            return 1;
        }
    }

    static Process Start(string role, string token, bool redirect = false) =>
        Process.Start(new ProcessStartInfo(Host)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirect,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            ArgumentList = { Dll, role, token }
        }) ?? throw new InvalidOperationException("Could not start " + role);

    static void Mark(string path) => File.Open(path, FileMode.CreateNew, FileAccess.Write).Dispose();

    static int Child(string[] args)
    {
        Require(args.Length == 2 && args[0] is "worker" or "leader" or "leaf" or "sentinel" or "guardian" or "pipe-worker",
                "Invalid internal role");
        string token = args[1];
        Require(token.StartsWith("AB29-", StringComparison.Ordinal) &&
                Guid.TryParseExact(token.AsSpan(5), "N", out _) && token.Length == 37, "Invalid marker token");
        string dir = Path.Combine(Path.GetTempPath(), token);
        Require((File.GetAttributes(dir) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                == FileAttributes.Directory, "Invalid marker directory");
        if (args[0] == "guardian") return Guardian(dir, token);
        Mark(Path.Combine(dir, args[0]));
        if (args[0] == "pipe-worker")
        {
            Console.WriteLine(OutLine);
            Console.Out.Flush();
            Console.Error.WriteLine(ErrLine);
            Console.Error.Flush();
        }
        if (args[0] == "leader")
        {
            using Process leaf = Start("leaf", token);
            return 0;
        }
        if (args[0] == "sentinel")
        {
            Until(() => File.Exists(Path.Combine(dir, "release")), "sentinel release", LifetimeMs);
            return 0;
        }
        Thread.Sleep(LifetimeMs);
        return 2; // Lifetime expired without job shutdown.
    }

    static void Run(DirectoryInfo dir)
    {
        using Process sentinel = Start("sentinel", dir.Name);
        try
        {
            Until(() => File.Exists(Path.Combine(dir.FullName, "sentinel")), "sentinel startup");
            RunCase(dir, sentinel, "worker");
            RunCase(dir, sentinel, "leader");
            GuardianLoss(dir, sentinel);
            Require(!sentinel.HasExited, "Sentinel died during job shutdown");
        }
        finally
        {
            Mark(Path.Combine(dir.FullName, "release"));
            Require(sentinel.WaitForExit(TimeoutMs) && sentinel.ExitCode == 0, "Sentinel release failed");
        }
    }

    static void RunCase(DirectoryInfo dir, Process sentinel, string role)
    {
        string marker = Path.Combine(dir.FullName, role);
        nint job = CreateJobObjectW(0, null);
        Check(job != 0, "CreateJobObjectW");
        try
        {
            Extended limits = default;
            limits.Basic.Flags = KillOnClose;
            Check(SetInformationJobObject(job, ExtendedLimits, ref limits, Marshal.SizeOf<Extended>()),
                  "SetInformationJobObject");
            Check(IsProcessInJob(sentinel.Handle, job, out bool outsideMember), "Sentinel membership");
            Require(!outsideMember && !sentinel.HasExited, "Sentinel must be alive outside job");

            // Windows file names cannot contain quotes. The other two tokens are generated here.
            var command = new StringBuilder($"\"{Host}\" \"{Dll}\" {role} {dir.Name}");
            Startup startup = new() { Size = Marshal.SizeOf<Startup>() };
            Check(CreateProcessW(Host, command, 0, 0, false, Suspended, 0, null, ref startup, out var pi),
                  "CreateProcessW");
            try
            {
                Check(AssignProcessToJobObject(job, pi.Process),
                      "AssignProcessToJobObject (check host/nested job restrictions)");
                Check(IsProcessInJob(pi.Process, job, out bool member), "Root membership");
                Require(member && !File.Exists(marker), "Membership or pre-resume marker check failed");
                Stopwatch elapsed = Stopwatch.StartNew();
                uint previous = ResumeThread(pi.Thread);
                Check(previous != uint.MaxValue, "ResumeThread");
                Require(previous == 1, "Unexpected suspend count");
                Until(() => File.Exists(marker), role + " marker");

                if (role == "worker")
                {
                    Require(WaitForSingleObject(pi.Process, 0) == WaitTimeout, "Worker not alive");
                    Check(CloseHandle(job), "Close last job handle");
                    job = 0;
                    Wait(pi.Process, "worker after job close");
                }
                else
                {
                    Wait(pi.Process, "leader");
                    Check(GetExitCodeProcess(pi.Process, out uint code), "Leader exit code");
                    Require(code == 0, "Leader failed to launch leaf");
                    Until(() => File.Exists(Path.Combine(dir.FullName, "leaf")), "leaf marker");
                    Require(Active(job) > 0, "No active member after leader exit");
                    Check(TerminateJobObject(job, 42), "TerminateJobObject");
                    Until(() => Active(job) == 0, "empty job");
                }
                Require(elapsed.ElapsedMilliseconds < LifetimeMs, "Child lifetime could mask shutdown");
                Require(!sentinel.HasExited, "Sentinel exited early");
            }
            catch
            {
                // Also covers an unassigned, still-suspended root.
                CleanupRoot(pi.Process);
                throw;
            }
            finally
            {
                try { Check(CloseHandle(pi.Thread), "Close thread"); }
                finally { Check(CloseHandle(pi.Process), "Close process"); }
            }
        }
        finally
        {
            if (job != 0) Check(CloseHandle(job), "Close job");
        }
        Console.WriteLine(role == "worker" ? "ok Win32: kill on last job close"
                                          : "ok Win32: leaf survived leader, job drained to zero");
    }

    static void CleanupRoot(nint process)
    {
        if (WaitForSingleObject(process, 0) != 0)
        {
            bool killed = TerminateProcess(process, 43);
            int error = Marshal.GetLastWin32Error();
            if (!killed && WaitForSingleObject(process, 0) != 0)
                throw new Win32Exception(error, "TerminateProcess cleanup failed");
            Wait(process, "root cleanup");
        }
    }

    static void GuardianLoss(DirectoryInfo dir, Process sentinel)
    {
        string ready = Path.Combine(dir.FullName, "ready");
        Stopwatch elapsed = Stopwatch.StartNew();
        using Process guardian = Start("guardian", dir.Name, redirect: true);
        nint worker = 0;
        try
        {
            Until(() => File.Exists(ready) || guardian.HasExited, "guardian startup");
            Require(!guardian.HasExited, "Guardian exited before handoff");
            Require(nint.TryParse(File.ReadAllText(ready), out nint source) && source > 0, "Invalid owned worker handle");
            Check(DuplicateHandle(guardian.Handle, source, GetCurrentProcess(), out var copy,
                                  Synchronize | QueryLimited | Terminate, false, 0), "Duplicate worker");
            worker = copy;
            var stdout = guardian.StandardOutput;
            var stderr = guardian.StandardError;
            var firstOut = stdout.ReadLineAsync();
            var firstErr = stderr.ReadLineAsync();
            Require(firstOut.Wait(TimeoutMs) && firstErr.Wait(TimeoutMs) &&
                    firstOut.Result == OutLine && firstErr.Result == ErrLine, "Missing worker lines");
            Require(WaitForSingleObject(worker, 0) == WaitTimeout, "Worker exited before drain");
            var tailOut = stdout.ReadToEndAsync();
            var tailErr = stderr.ReadToEndAsync();
            Thread.Sleep(100);
            Require(!tailOut.IsCompleted && !tailErr.IsCompleted &&
                    WaitForSingleObject(worker, 0) == WaitTimeout && !guardian.HasExited &&
                    !sentinel.HasExited, "Expected live processes and pending pipes");
            Check(TerminateProcess(guardian.Handle, 42), "Terminate owned guardian");
            Require(guardian.WaitForExit(TimeoutMs) && guardian.ExitCode == 42, "Guardian kill failed");
            Wait(worker, "worker after guardian loss");
            Require(tailOut.Wait(TimeoutMs) && tailErr.Wait(TimeoutMs) &&
                    tailOut.Result.Length == 0 && tailErr.Result.Length == 0, "Expected clean EOF");
            Require(elapsed.ElapsedMilliseconds < LifetimeMs && !sentinel.HasExited,
                    "Lifetime expired or sentinel lost");
        }
        catch
        {
            try
            {
                // Allow assignment or suspended-root cleanup to finish before forcing exit.
                if (!guardian.HasExited)
                {
                    try { Mark(Path.Combine(dir.FullName, "abort")); }
                    finally
                    {
                        if (!guardian.WaitForExit(TimeoutMs))
                        {
                            // Before proven assignment/handoff, never force guardian loss: it could leave
                            // an unassigned suspended process. Fail the isolated runner instead.
                            Require(worker != 0 || File.Exists(ready), "Pre-handoff guardian cleanup not proven");
                            Check(TerminateProcess(guardian.Handle, 43), "Terminate owned guardian for cleanup");
                            Require(guardian.WaitForExit(TimeoutMs), "Guardian cleanup failed");
                        }
                    }
                }
            }
            finally { if (worker != 0) CleanupRoot(worker); }
            throw;
        }
        finally { if (worker != 0) Check(CloseHandle(worker), "Close duplicate"); }
        Console.WriteLine("ok Win32: guardian loss killed owned worker; stdout and stderr EOF");
    }

    static int Guardian(string dir, string token)
    {
        nint job = CreateJobObjectW(0, null);
        Check(job != 0, "Create guardian job");
        ProcessInfo pi = default;
        try
        {
            Check(GetHandleInformation(job, out uint flags), "Guardian job flags");
            Require((flags & Inherit) == 0, "Inheritable job");
            Extended limits = default;
            limits.Basic.Flags = KillOnClose;
            Check(SetInformationJobObject(job, ExtendedLimits, ref limits, Marshal.SizeOf<Extended>()),
                  "Guardian job limits");
            CreatePipeWorker(token, ref pi);
            Check(AssignProcessToJobObject(job, pi.Process), "Assign pipe worker");
            Check(IsProcessInJob(pi.Process, job, out bool member), "Pipe worker membership");
            Require(member && !File.Exists(Path.Combine(dir, "pipe-worker")), "Invalid suspended worker");
            Require(ResumeThread(pi.Thread) == 1, "Resume pipe worker");
            Check(CloseHandle(pi.Thread), "Close worker thread");
            pi.Thread = 0;

            // Publish only after dropping all guardian pipe copies and the thread handle.
            string pending = Path.Combine(dir, "pending");
            using (var writer = new StreamWriter(File.Open(pending, FileMode.CreateNew, FileAccess.Write)))
                writer.Write(pi.Process.ToString());
            File.Move(pending, Path.Combine(dir, "ready"));
            Until(() => File.Exists(Path.Combine(dir, "abort")) ||
                        WaitForSingleObject(pi.Process, 0) != WaitTimeout, "guardian lifetime", LifetimeMs);
            return 2;
        }
        catch
        {
            if (pi.Process != 0) CleanupRoot(pi.Process);
            throw;
        }
        finally
        {
            if (pi.Thread != 0) CloseHandle(pi.Thread);
            if (pi.Process != 0) CloseHandle(pi.Process);
            Check(CloseHandle(job), "Close guardian job");
        }
    }

    static SafeFileHandle PipeCopy(int id)
    {
        nint original = GetStdHandle(id);
        Require(GetFileType(original) == 3, "Expected redirected pipe");
        Check(SetHandleInformation(original, Inherit, 0), "Clear standard handle inheritance");
        nint self = GetCurrentProcess();
        Check(DuplicateHandle(self, original, self, out var copy, 0, true, SameAccess), "Duplicate pipe");
        return new SafeFileHandle(copy, ownsHandle: true);
    }

    static void CreatePipeWorker(string token, ref ProcessInfo pi)
    {
        using var input = PipeCopy(-10);
        using var output = PipeCopy(-11);
        using var error = PipeCopy(-12);
        StartupEx startup = default;
        startup.Startup.Size = Marshal.SizeOf<StartupEx>();
        startup.Startup.Flags = UseStdHandles;
        startup.Startup.Input = input.DangerousGetHandle();
        startup.Startup.Output = output.DangerousGetHandle();
        startup.Startup.Error = error.DangerousGetHandle();

        nuint size = 0;
        Require(!InitializeProcThreadAttributeList(0, 1, 0, ref size) &&
                Marshal.GetLastWin32Error() == 122 && size > 0, "Attribute list size");
        startup.Attributes = Marshal.AllocHGlobal(checked((nint)size));
        nint handles = 0;
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref size), "Initialize list");
            initialized = true;
            int bytes = 3 * IntPtr.Size;
            handles = Marshal.AllocHGlobal(bytes);
            Marshal.Copy(new[] { startup.Startup.Input, startup.Startup.Output, startup.Startup.Error },
                         0, handles, 3);
            Check(UpdateProcThreadAttribute(startup.Attributes, 0, HandleList, handles, (nuint)bytes, 0, 0),
                  "Set pipe handle list");
            var command = new StringBuilder($"\"{Host}\" \"{Dll}\" pipe-worker {token}");
            Check(CreateProcessW(Host, command, 0, 0, true, Suspended | ExtendedStartup, 0, null,
                                 ref startup, out var created), "Create pipe worker");
            pi = created;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(startup.Attributes);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(startup.Attributes);
        }
        foreach (int id in new[] { -10, -11, -12 })
        {
            nint original = GetStdHandle(id);
            Check(SetStdHandle(id, 0), "Detach guardian pipe");
            Check(CloseHandle(original), "Close guardian pipe");
        }
    }

    static uint Active(nint job)
    {
        Check(QueryInformationJobObject(job, BasicAccounting, out var info, Marshal.SizeOf<Accounting>(), 0),
              "QueryInformationJobObject");
        return info.ActiveProcesses;
    }

    static void Wait(nint process, string what)
    {
        uint result = WaitForSingleObject(process, TimeoutMs);
        Check(result != uint.MaxValue, "WaitForSingleObject: " + what);
        Require(result == 0, "Wait failed or timed out: " + what);
    }

    static void Until(Func<bool> ready, string what, int timeout = TimeoutMs)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!ready())
        {
            Require(timer.ElapsedMilliseconds < timeout, "Timed out: " + what);
            Thread.Sleep(20);
        }
    }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static void Check(bool ok, string operation)
    {
        if (ok) return;
        int error = Marshal.GetLastWin32Error();
        throw new Win32Exception(error, $"{operation} failed (Win32 {error})");
    }

    // Sequential Win32 layouts with pointer-sized SIZE_T, ULONG_PTR and HANDLE fields.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupEx
    {
        public Startup Startup;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Basic
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Extended
    {
        public Basic Basic;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Accounting
    {
        public long User, KernelTime, PeriodUser, PeriodKernel;
        public uint Faults, TotalProcesses, ActiveProcesses, Terminated;
    }

    [DllImport(Kernel, ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateDirectoryW(string path, nint attributes);
    [DllImport(Kernel, ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateJobObjectW(nint attributes, string? name);
    [DllImport(Kernel, ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? directory,
        ref Startup startup, out ProcessInfo info);
    [DllImport(Kernel, ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? directory,
        ref StartupEx startup, out ProcessInfo info);
    [DllImport(Kernel)]
    static extern nint GetCurrentProcess();
    [DllImport(Kernel, SetLastError = true)]
    static extern nint GetStdHandle(int id);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool SetStdHandle(int id, nint handle);
    [DllImport(Kernel, SetLastError = true)]
    static extern uint GetFileType(nint handle);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool GetHandleInformation(nint handle, out uint flags);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool DuplicateHandle(nint source, nint handle, nint target, out nint copy,
        uint access, bool inherit, uint options);
    [DllImport(Kernel, ExactSpelling = true, SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint size);
    [DllImport(Kernel, ExactSpelling = true, SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value,
        nuint size, nint previous, nint returned);
    [DllImport(Kernel, ExactSpelling = true)]
    static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool SetInformationJobObject(nint job, int kind, ref Extended limits, int size);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool QueryInformationJobObject(nint job, int kind, out Accounting info, int size, nint written);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool IsProcessInJob(nint process, nint job, out bool member);
    [DllImport(Kernel, SetLastError = true)]
    static extern uint ResumeThread(nint thread);
    [DllImport(Kernel, SetLastError = true)]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool TerminateProcess(nint process, uint code);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool TerminateJobObject(nint job, uint code);
    [DllImport(Kernel, SetLastError = true)]
    static extern bool CloseHandle(nint handle);
}
