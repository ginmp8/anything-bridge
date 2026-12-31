#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class NativeWindowsJobProof
{
    const int TimeoutMs = 10_000;
    const int LifetimeMs = 90_000;
    const uint Suspended = 4, KillOnClose = 0x2000, WaitTimeout = 258;
    const int BasicAccounting = 1, ExtendedLimits = 9;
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
                foreach (string name in new[] { "worker", "leader", "leaf", "sentinel", "release" })
                    File.Delete(Path.Combine(dir.FullName, name));
                dir.Delete();
            }
            Console.WriteLine("PASS: 2/2 native Windows job cases and sentinel");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: Windows job proof: " + ex.Message);
            return 1;
        }
    }

    static Process Start(string role, string token) =>
        Process.Start(new ProcessStartInfo(Host)
        {
            UseShellExecute = false,
            ArgumentList = { Dll, role, token }
        }) ?? throw new InvalidOperationException("Could not start " + role);

    static void Mark(string path) => File.Open(path, FileMode.CreateNew, FileAccess.Write).Dispose();

    static int Child(string[] args)
    {
        Require(args.Length == 2 && args[0] is "worker" or "leader" or "leaf" or "sentinel",
                "Invalid internal role");
        string token = args[1];
        Require(token.StartsWith("AB29-", StringComparison.Ordinal) &&
                Guid.TryParseExact(token.AsSpan(5), "N", out _) && token.Length == 37, "Invalid marker token");
        string dir = Path.Combine(Path.GetTempPath(), token);
        Require((File.GetAttributes(dir) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                == FileAttributes.Directory, "Invalid marker directory");
        Mark(Path.Combine(dir, args[0]));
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
                if (WaitForSingleObject(pi.Process, 0) != 0)
                {
                    bool killed = TerminateProcess(pi.Process, 43);
                    int error = Marshal.GetLastWin32Error();
                    if (!killed && WaitForSingleObject(pi.Process, 0) != 0)
                        throw new Win32Exception(error, "TerminateProcess cleanup failed");
                    Wait(pi.Process, "root cleanup");
                }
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
