using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AnythingBridge;

/// <summary>Typed Windows command-line and environment-block construction; no shell and no raw argument strings.</summary>
internal static class WindowsProcessArguments
{
    internal const int MaximumCommandLineCharacters = 32_766;

    internal static string BuildCommandLine(string applicationPath, IEnumerable<string> arguments)
    {
        if (string.IsNullOrEmpty(applicationPath) || applicationPath.Contains('\0') || applicationPath.Contains('"'))
            throw new ArgumentException("The application path is not valid.", nameof(applicationPath));

        var builder = new StringBuilder();
        builder.Append('"').Append(applicationPath).Append('"');
        foreach (var argument in arguments)
        {
            if (argument is null || argument.Contains('\0'))
                throw new ArgumentException("A process argument is not valid.", nameof(arguments));
            builder.Append(' ');
            AppendArgument(builder, argument);
        }

        if (builder.Length > MaximumCommandLineCharacters)
            throw new ArgumentException("The command line is too long.", nameof(arguments));
        return builder.ToString();
    }

    // Windows CRT (CommandLineToArgvW compatible) quoting: backslashes are literal
    // unless they precede a double quote, including the closing quote we add.
    internal static void AppendArgument(StringBuilder builder, string argument)
    {
        if (argument.Length != 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        for (var index = 0; index < argument.Length;)
        {
            var current = argument[index++];
            if (current == '\\')
            {
                var backslashes = 1;
                while (index < argument.Length && argument[index] == '\\')
                {
                    index++;
                    backslashes++;
                }

                if (index == argument.Length)
                {
                    builder.Append('\\', backslashes * 2);
                }
                else if (argument[index] == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1).Append('"');
                    index++;
                }
                else
                {
                    builder.Append('\\', backslashes);
                }
            }
            else if (current == '"')
            {
                builder.Append('\\').Append('"');
            }
            else
            {
                builder.Append(current);
            }
        }

        builder.Append('"');
    }

    // UTF-16 "key=value\0" entries sorted case-insensitively, ended by an extra NUL.
    // An empty environment is the two-NUL block that CreateProcess accepts.
    internal static string BuildEnvironmentBlock(IEnumerable<KeyValuePair<string, string?>> environment)
    {
        var entries = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in environment)
        {
            if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0') ||
                value is null || value.Contains('\0') || !seen.Add(key))
                throw new ArgumentException("The process environment is not valid.", nameof(environment));
            entries.Add(new(key, value));
        }

        if (entries.Count == 0)
            return "\0\0";
        entries.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Key, right.Key));
        var builder = new StringBuilder();
        foreach (var (key, value) in entries)
            builder.Append(key).Append('=').Append(value).Append('\0');
        return builder.Append('\0').ToString();
    }
}

/// <summary>
/// A Windows child created directly inside an unnamed kill-on-close Job Object with only three
/// explicitly inherited pipe handles. Creation never falls back to Process.Start.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsOwnedProcess : IDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const nint ProcThreadAttributeJobList = 0x0002000D;
    private const nint ProcThreadAttributeHandleList = 0x00020002;
    private const uint PipeAccessInbound = 0x00000001;
    private const uint PipeAccessOutbound = 0x00000002;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private const int ErrorInsufficientBuffer = 122;

    private readonly object _gate = new();
    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _process;
    private readonly CancellationTokenSource _io = new();
    private bool? _terminated;
    private Task<bool>? _stop;
    private int _disposed;

    private WindowsOwnedProcess(SafeFileHandle job, SafeFileHandle process, StreamReader output, StreamReader error)
    {
        _job = job;
        _process = process;
        StandardOutput = output;
        StandardError = error;
    }

    internal StreamReader StandardOutput { get; }
    internal StreamReader StandardError { get; }

    /// <summary>Cancelled when the owned process is stopped; pipe readers must link to it.</summary>
    internal CancellationToken StopToken => _io.Token;

    internal static WindowsOwnedProcess Start(string pinnedExecutable, ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (startInfo.UseShellExecute || !startInfo.RedirectStandardInput || !startInfo.RedirectStandardOutput ||
            !startInfo.RedirectStandardError || startInfo.Arguments.Length != 0 ||
            !string.Equals(startInfo.FileName, pinnedExecutable, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The process request is not an approved pinned launch.", nameof(startInfo));

        return Start(pinnedExecutable, startInfo.WorkingDirectory, startInfo.ArgumentList, startInfo.Environment,
            startInfo.StandardOutputEncoding ?? Encoding.UTF8, startInfo.StandardErrorEncoding ?? Encoding.UTF8);
    }

    internal static WindowsOwnedProcess Start(
        string applicationPath,
        string workingDirectory,
        IEnumerable<string> arguments,
        IEnumerable<KeyValuePair<string, string?>> environment,
        Encoding outputEncoding,
        Encoding errorEncoding)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(applicationPath) || applicationPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory) || workingDirectory.StartsWith(@"\\", StringComparison.Ordinal) ||
            workingDirectory.Contains('\0') || !Directory.Exists(workingDirectory))
            throw new ArgumentException("The executable and working directory must be absolute local paths.");

        var commandLine = WindowsProcessArguments.BuildCommandLine(applicationPath, arguments);
        var environmentBlock = WindowsProcessArguments.BuildEnvironmentBlock(environment);

        SafeFileHandle? job = null, process = null, thread = null;
        SafeFileHandle? stdinParent = null, stdinChild = null, outputParent = null, outputChild = null;
        SafeFileHandle? errorParent = null, errorChild = null;
        var attributeList = IntPtr.Zero;
        var attributesInitialized = false;
        var jobList = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var commandLinePointer = IntPtr.Zero;
        var environmentPointer = IntPtr.Zero;
        try
        {
            job = CreateConfiguredJob();
            CreatePipe(parentReads: false, out stdinParent, out stdinChild);
            CreatePipe(parentReads: true, out outputParent, out outputChild);
            CreatePipe(parentReads: true, out errorParent, out errorChild);

            nint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            if (size <= 0 || Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            attributeList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributeList, 2, 0, ref size))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            attributesInitialized = true;

            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeJobList, jobList, IntPtr.Size,
                    IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, stdinChild.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, outputChild.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, errorChild.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeHandleList, handleList,
                    IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            commandLinePointer = Marshal.StringToHGlobalUni(commandLine);
            environmentPointer = Marshal.StringToHGlobalUni(environmentBlock);
            var startup = new StartupInfoEx
            {
                lpAttributeList = attributeList,
                StartupInfo = new StartupInfo
                {
                    cb = (uint)Marshal.SizeOf<StartupInfoEx>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = stdinChild.DangerousGetHandle(),
                    hStdOutput = outputChild.DangerousGetHandle(),
                    hStdError = errorChild.DangerousGetHandle()
                }
            };

            if (!CreateProcessW(applicationPath, commandLinePointer, IntPtr.Zero, IntPtr.Zero, true,
                    CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow | ExtendedStartupInfoPresent,
                    environmentPointer, workingDirectory, ref startup, out var information))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            process = new SafeFileHandle(information.hProcess, ownsHandle: true);
            thread = new SafeFileHandle(information.hThread, ownsHandle: true);

            // The child holds its own copies; the parent must not keep any child-side end or stdin writer open.
            stdinChild.Dispose();
            outputChild.Dispose();
            errorChild.Dispose();
            stdinParent.Dispose();

            if (!IsProcessInJob(process, job, out var member) || !member)
                throw new InvalidOperationException("The suspended child is not a member of the owned job.");
            if (ResumeThread(thread) != 1)
                throw new InvalidOperationException("The suspended child could not be resumed exactly once.");
            thread.Dispose();

            var output = new StreamReader(new FileStream(outputParent, FileAccess.Read, 4096, isAsync: true),
                outputEncoding, detectEncodingFromByteOrderMarks: true, 4096);
            var error = new StreamReader(new FileStream(errorParent, FileAccess.Read, 4096, isAsync: true),
                errorEncoding, detectEncodingFromByteOrderMarks: true, 4096);
            var owned = new WindowsOwnedProcess(job, process, output, error);
            job = null;
            process = null;
            return owned;
        }
        catch
        {
            if (process is { IsInvalid: false, IsClosed: false })
                TerminateProcess(process, 1);
            if (job is { IsInvalid: false, IsClosed: false })
                TerminateJobObject(job, 1);
            throw;
        }
        finally
        {
            if (attributesInitialized) DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero) Marshal.FreeHGlobal(attributeList);
            if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (commandLinePointer != IntPtr.Zero) Marshal.FreeHGlobal(commandLinePointer);
            if (environmentPointer != IntPtr.Zero) Marshal.FreeHGlobal(environmentPointer);
            thread?.Dispose();
            stdinChild?.Dispose();
            outputChild?.Dispose();
            errorChild?.Dispose();
            stdinParent?.Dispose();
            if (process is not null || job is not null)
            {
                // Failed start (or leftover handles): release the parent ends, then the job last.
                outputParent?.Dispose();
                errorParent?.Dispose();
                process?.Dispose();
                job?.Dispose();
            }
        }
    }

    internal int ExitCode =>
        GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : throw new Win32Exception(Marshal.GetLastPInvokeError());

    /// <summary>Polls the owned process handle; never reacquires the process by PID.</summary>
    internal async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint result;
            try { result = WaitForSingleObject(_process, 0); }
            catch (ObjectDisposedException) { throw new OperationCanceledException(cancellationToken); }
            if (result == WaitObject0)
                return;
            if (result != WaitTimeout)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            await Task.Delay(10, cancellationToken);
        }
    }

    /// <summary>Idempotent, non-blocking request to terminate every process in the owned job.</summary>
    internal bool Terminate()
    {
        lock (_gate)
        {
            if (_terminated is { } cached)
                return cached;
            try { _terminated = TerminateJobObject(_job, 1) || ActiveProcessCount() == 0; }
            catch (ObjectDisposedException) { _terminated = false; }
            return _terminated.Value;
        }
    }

    /// <summary>Terminates the job and waits a bounded time for the root and every job member to exit.</summary>
    internal Task<bool> StopAsync()
    {
        lock (_gate)
            return _stop ??= StopCoreAsync();
    }

    private async Task<bool> StopCoreAsync()
    {
        var terminated = Terminate();
        var drained = false;
        using var bound = new CancellationTokenSource(StopTimeout);
        try
        {
            await WaitForExitAsync(bound.Token);
            while (ActiveProcessCount() is not 0)
            {
                bound.Token.ThrowIfCancellationRequested();
                await Task.Delay(10, bound.Token);
            }

            drained = true;
        }
        catch (Exception exception) when (exception is OperationCanceledException or Win32Exception or ObjectDisposedException)
        {
            // Not drained within the bound; the caller must not report success.
        }

        try { _io.Cancel(); }
        catch (ObjectDisposedException) { }
        return terminated && drained;
    }

    private uint? ActiveProcessCount()
    {
        var info = new JobBasicAccounting();
        return QueryInformationJobObject(_job, JobObjectBasicAccountingInformation, ref info,
            (uint)Marshal.SizeOf<JobBasicAccounting>(), IntPtr.Zero)
            ? info.ActiveProcesses
            : null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { Terminate(); } catch (Exception exception) when (exception is Win32Exception or ObjectDisposedException) { }
        try { _io.Cancel(); } catch (ObjectDisposedException) { }
        // Release the job before disposing pipe readers, even if explicit termination failed.
        // Owned descendants must not keep the pipe cleanup waiting.
        _job.Dispose();
        try { StandardOutput.Dispose(); }
        finally
        {
            try { StandardError.Dispose(); }
            finally { _process.Dispose(); _io.Dispose(); }
        }
    }

    private static SafeFileHandle CreateConfiguredJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (!GetHandleInformation(job, out var flags) || (flags & 1) != 0)
                throw new InvalidOperationException("The owned job handle must not be inheritable.");
            // Only kill-on-close: no breakaway or silent-breakaway permission is granted.
            var limits = new JobExtendedLimit { Basic = new JobBasicLimit { LimitFlags = JobObjectLimitKillOnJobClose } };
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits,
                    (uint)Marshal.SizeOf<JobExtendedLimit>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    // Non-inheritable overlapped server end for the parent (async, cancellable) and an
    // inheritable synchronous client end for the child.
    private static void CreatePipe(bool parentReads, out SafeFileHandle parent, out SafeFileHandle child)
    {
        var name = $@"\\.\pipe\AnythingBridge.{Environment.ProcessId}.{Guid.NewGuid():N}";
        parent = CreateNamedPipeW(name,
            (parentReads ? PipeAccessInbound : PipeAccessOutbound) | FileFlagOverlapped | FileFlagFirstPipeInstance,
            PipeRejectRemoteClients, 1, 4096, 4096, 0, IntPtr.Zero);
        if (parent.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var inheritable = new SecurityAttributes { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), InheritHandle = 1 };
        child = CreateFileW(name, parentReads ? GenericWrite : GenericRead, 0, ref inheritable, OpenExisting,
            FileAttributeNormal, IntPtr.Zero);
        if (child.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            parent.Dispose();
            throw new Win32Exception(error);
        }
        // Both ends are opened here, before any child is created. Reject a raced connection
        // or wrong inheritance flags rather than sending data to an unowned endpoint.
        if (!GetNamedPipeClientProcessId(parent, out var clientPid) || clientPid != (uint)Environment.ProcessId ||
            !GetHandleInformation(parent, out var parentFlags) || (parentFlags & 1) != 0 ||
            !GetHandleInformation(child, out var childFlags) || (childFlags & 1) == 0)
        {
            child.Dispose();
            parent.Dispose();
            throw new InvalidOperationException("The owned pipe endpoint or inheritance flags did not match.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public uint InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit Basic;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobExtendedLimit information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, ref JobBasicAccounting information, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafeFileHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(SafeFileHandle handle, out uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, IntPtr securityAttributes);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share,
        ref SecurityAttributes securityAttributes, uint disposition, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int attributeCount, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nint attribute, IntPtr value,
        nint size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string applicationName, IntPtr commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);
}
