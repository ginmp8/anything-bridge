using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AnythingBridge;

internal enum ExecutionReceiptState : byte
{
    Pending = 1,
    Completed = 2,
    Interrupted = 3
}

/// <summary>
/// Internal receipt primitive, not a public command or gateway. A trusted caller
/// provisions the private local directory, authenticates the client, and supplies
/// opaque operation and client IDs. The journal neither grants access nor replays work.
/// </summary>
internal sealed class ExecutionReceiptJournal : IDisposable
{
    internal static string FileName(bool scoped) => scoped ? "scoped-execution-receipts.bin" : "execution-receipts.bin";
    private const byte FormatVersion = 1;
    private const int HeaderPrefixLength = 8;
    private const int HeaderLength = HeaderPrefixLength + 32;
    private const int RecordPrefixLength = 48;
    private const int RecordLength = RecordPrefixLength + 32;
    private const int MaximumRecords = 128;
    private const int MaximumOperations = MaximumRecords / 2;
    private const long MaximumJournalLength = HeaderLength + (long)MaximumRecords * RecordLength;
    internal const int Capacity = MaximumOperations;

    internal static ReceiptCapacitySnapshot InspectReadOnly(FileStream stream, bool scoped)
    {
        ValidateLength(stream.Length);
        var records = (int)((stream.Length - HeaderLength) / RecordLength);
        Span<byte> header = stackalloc byte[HeaderLength];
        stream.Position = 0;
        stream.ReadExactly(header);
        ValidateHeader(header, scoped);

        var receipts = new Dictionary<Guid, Receipt>();
        Span<byte> bytes = stackalloc byte[RecordLength];
        var applied = 0;
        for (var index = 0; index < records; index++)
        {
            stream.ReadExactly(bytes);
            var record = ParseRecord(bytes, (ulong)index + 1);
            ApplyLoadedRecord(receipts, ref applied, record);
        }

        var pending = receipts.Values.Count(receipt => receipt.State == ExecutionReceiptState.Pending);
        if (records + pending > MaximumRecords)
            throw new InvalidDataException("Receipt journal has insufficient reserved recovery capacity.");
        return new ReceiptCapacitySnapshot(Capacity, receipts.Count, Capacity - receipts.Count, pending,
            receipts.Values.Count(receipt => receipt.State == ExecutionReceiptState.Completed),
            receipts.Values.Count(receipt => receipt.State == ExecutionReceiptState.Interrupted));
    }

    private static readonly byte[] HeaderMagic = "ABRJ"u8.ToArray();
    private static readonly byte[] RecordMagic = "ABRR"u8.ToArray();
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly object _gate = new();
    private readonly FileStream _stream;
    private readonly bool _scoped;
    internal bool IsScoped => _scoped;
    private readonly Dictionary<Guid, Receipt> _receipts = new();
    private int _recordCount;
    private bool _poisoned;
    private bool _disposed;

    private ExecutionReceiptJournal(FileStream stream, bool readExisting, bool scoped)
    {
        _stream = stream;
        _scoped = scoped;
        if (readExisting)
            LoadAndRecover();
    }

    /// <summary>Explicit first initialization, never overwrites existing storage.</summary>
    internal static ExecutionReceiptJournal CreateNew(string trustedDirectory, bool scoped = false)
    {
        var path = Path.Combine(ValidateTrustedDirectory(trustedDirectory), FileName(scoped));
        FileStream? stream = null;
        try
        {
            stream = OpenExclusive(path, FileMode.CreateNew);
            ValidateJournalFile(path);
            ValidatePrivateFileMode(path);
            stream.Write(CreateHeader(scoped));
            stream.Flush(flushToDisk: true);
            var journal = new ExecutionReceiptJournal(stream, readExisting: false, scoped);
            stream = null;
            return journal;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>Reopens existing state only. Missing or invalid state fails closed.</summary>
    internal static ExecutionReceiptJournal Open(string trustedDirectory, bool scoped = false)
    {
        var path = Path.Combine(ValidateTrustedDirectory(trustedDirectory), FileName(scoped));
        ValidateJournalFile(path);
        ValidatePrivateFileMode(path);
        ValidateLength(new FileInfo(path).Length);

        FileStream? stream = null;
        try
        {
            stream = OpenExclusive(path, FileMode.Open);
            ValidateJournalFile(path);
            ValidatePrivateFileMode(path);
            // LoadAndRecover checks the length and contents again from this handle.
            var journal = new ExecutionReceiptJournal(stream, readExisting: true, scoped);
            stream = null;
            return journal;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>Durably admits a new operation before returning true; never admits an existing ID.</summary>
    internal bool TryBegin(Guid clientId, Guid operationId)
    {
        ValidateIds(clientId, operationId);
        lock (_gate)
        {
            EnsureUsable();
            // Reserve two records per operation, including every pending operation's
            // terminal record. Reopening at capacity must still allow recovery.
            if (_receipts.ContainsKey(operationId) || _receipts.Count >= MaximumOperations)
                return false;

            _receipts.Add(operationId, new Receipt(clientId, ExecutionReceiptState.Pending));
            // A failed write poisons this instance. The caller never receives an
            // admission result until the receipt has been flushed.
            AppendRecord(ExecutionReceiptState.Pending, clientId, operationId);
            return true;
        }
    }

    /// <summary>Durably marks this client's currently pending receipt completed.</summary>
    internal bool TryComplete(Guid clientId, Guid operationId)
    {
        ValidateIds(clientId, operationId);
        lock (_gate)
        {
            EnsureUsable();
            if (!_receipts.TryGetValue(operationId, out var receipt) ||
                receipt.ClientId != clientId || receipt.State != ExecutionReceiptState.Pending)
                return false;

            _receipts[operationId] = receipt with { State = ExecutionReceiptState.Completed };
            AppendRecord(ExecutionReceiptState.Completed, clientId, operationId);
            return true;
        }
    }

    /// <summary>Durably marks this client's currently pending receipt interrupted.</summary>
    internal bool TryInterrupt(Guid clientId, Guid operationId)
    {
        ValidateIds(clientId, operationId);
        lock (_gate)
        {
            EnsureUsable();
            if (!_receipts.TryGetValue(operationId, out var receipt) ||
                receipt.ClientId != clientId || receipt.State != ExecutionReceiptState.Pending)
                return false;

            _receipts[operationId] = receipt with { State = ExecutionReceiptState.Interrupted };
            AppendRecord(ExecutionReceiptState.Interrupted, clientId, operationId);
            return true;
        }
    }

    /// <summary>Unknown operations and operations belonging to other clients both return null.</summary>
    internal ExecutionReceiptState? GetState(Guid clientId, Guid operationId)
    {
        ValidateIds(clientId, operationId);
        lock (_gate)
        {
            EnsureUsable();
            return _receipts.TryGetValue(operationId, out var receipt) && receipt.ClientId == clientId
                ? receipt.State
                : null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _stream.Dispose();
        }
    }

    private void LoadAndRecover()
    {
        try
        {
            ValidateLength(_stream.Length);
            var recordCount = (int)((_stream.Length - HeaderLength) / RecordLength);

            Span<byte> header = stackalloc byte[HeaderLength];
            _stream.Position = 0;
            _stream.ReadExactly(header);
            ValidateHeader(header, _scoped);

            Span<byte> recordBytes = stackalloc byte[RecordLength];
            for (var index = 0; index < recordCount; index++)
            {
                _stream.ReadExactly(recordBytes);
                var record = ParseRecord(recordBytes, expectedSequence: (ulong)index + 1);
                ApplyLoadedRecord(_receipts, ref _recordCount, record);
            }

            _stream.Position = _stream.Length;
            // Validate all prior state before modifying it. No old operation is replayed.
            var pending = _receipts
                .Where(pair => pair.Value.State == ExecutionReceiptState.Pending)
                .Select(pair => (OperationId: pair.Key, ClientId: pair.Value.ClientId))
                .ToArray();
            if (_recordCount + pending.Length > MaximumRecords)
                throw new InvalidDataException("Receipt journal has insufficient reserved recovery capacity.");

            foreach (var item in pending)
            {
                AppendRecord(ExecutionReceiptState.Interrupted, item.ClientId, item.OperationId);
                _receipts[item.OperationId] = new Receipt(item.ClientId, ExecutionReceiptState.Interrupted);
            }
        }
        catch
        {
            _poisoned = true;
            throw;
        }
    }

    private static void ApplyLoadedRecord(Dictionary<Guid, Receipt> receipts, ref int recordCount, ParsedRecord record)
    {
        if (record.Sequence != (ulong)recordCount + 1)
            throw new InvalidDataException("Receipt journal sequence is invalid.");

        switch (record.State)
        {
            case ExecutionReceiptState.Pending:
                if (receipts.Count >= MaximumOperations)
                    throw new InvalidDataException("Receipt journal exceeds its operation limit.");
                if (!receipts.TryAdd(record.OperationId,
                        new Receipt(record.ClientId, ExecutionReceiptState.Pending)))
                    throw new InvalidDataException("Receipt operation was admitted more than once.");
                break;
            case ExecutionReceiptState.Completed:
            case ExecutionReceiptState.Interrupted:
                if (!receipts.TryGetValue(record.OperationId, out var prior) ||
                    prior.ClientId != record.ClientId || prior.State != ExecutionReceiptState.Pending)
                    throw new InvalidDataException("Receipt journal contains an invalid state transition.");
                receipts[record.OperationId] = new Receipt(record.ClientId, record.State);
                break;
            default:
                throw new InvalidDataException("Receipt journal state is invalid.");
        }
        recordCount++;
    }

    private void AppendRecord(ExecutionReceiptState state, Guid clientId, Guid operationId)
    {
        // Stay poisoned on any exceptional write/encoding path, so no later caller
        // can dispatch based on a possibly partially persisted in-memory state.
        _poisoned = true;
        if (_recordCount >= MaximumRecords)
            throw new InvalidOperationException("Receipt journal reached its fixed record limit.");

        Span<byte> bytes = stackalloc byte[RecordLength];
        bytes.Clear();
        RecordMagic.AsSpan().CopyTo(bytes);
        bytes[4] = FormatVersion;
        bytes[5] = (byte)state;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(8, 8), (ulong)_recordCount + 1);
        clientId.TryWriteBytes(bytes.Slice(16, 16));
        operationId.TryWriteBytes(bytes.Slice(32, 16));
        SHA256.HashData(bytes[..RecordPrefixLength], bytes[RecordPrefixLength..]);

        _stream.Position = _stream.Length;
        _stream.Write(bytes);
        _stream.Flush(flushToDisk: true);
        _recordCount++;
        _poisoned = false;
    }

    private static ParsedRecord ParseRecord(ReadOnlySpan<byte> bytes, ulong expectedSequence)
    {
        if (!bytes[..4].SequenceEqual(RecordMagic) || bytes[4] != FormatVersion ||
            bytes[6] != 0 || bytes[7] != 0)
            throw new InvalidDataException("Receipt journal record header is invalid.");

        Span<byte> expectedHash = stackalloc byte[32];
        SHA256.HashData(bytes[..RecordPrefixLength], expectedHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, bytes[RecordPrefixLength..]))
            throw new InvalidDataException("Receipt journal record checksum is invalid.");

        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8, 8));
        if (sequence != expectedSequence)
            throw new InvalidDataException("Receipt journal sequence is invalid.");

        var state = bytes[5] switch
        {
            (byte)ExecutionReceiptState.Pending => ExecutionReceiptState.Pending,
            (byte)ExecutionReceiptState.Completed => ExecutionReceiptState.Completed,
            (byte)ExecutionReceiptState.Interrupted => ExecutionReceiptState.Interrupted,
            _ => throw new InvalidDataException("Receipt journal state is invalid.")
        };

        var clientId = new Guid(bytes.Slice(16, 16));
        var operationId = new Guid(bytes.Slice(32, 16));
        if (clientId == Guid.Empty || operationId == Guid.Empty)
            throw new InvalidDataException("Receipt journal contains an empty identifier.");
        return new ParsedRecord(sequence, state, clientId, operationId);
    }

    private static byte[] CreateHeader(bool scoped)
    {
        var header = new byte[HeaderLength];
        HeaderMagic.AsSpan().CopyTo(header);
        header[4] = FormatVersion;
        header[5] = scoped ? (byte)1 : (byte)0;
        SHA256.HashData(header.AsSpan(0, HeaderPrefixLength), header.AsSpan(HeaderPrefixLength, 32));
        return header;
    }

    private static void ValidateHeader(ReadOnlySpan<byte> header, bool scoped)
    {
        if (!header[..4].SequenceEqual(HeaderMagic) || header[4] != FormatVersion ||
            header[5] != (scoped ? (byte)1 : (byte)0) || header[6] != 0 || header[7] != 0)
            throw new InvalidDataException("Receipt journal header is invalid.");

        Span<byte> expectedHash = stackalloc byte[32];
        SHA256.HashData(header[..HeaderPrefixLength], expectedHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, header[HeaderPrefixLength..]))
            throw new InvalidDataException("Receipt journal header checksum is invalid.");
    }

    private static void ValidateLength(long length)
    {
        if (length < HeaderLength || length > MaximumJournalLength ||
            (length - HeaderLength) % RecordLength != 0)
            throw new InvalidDataException("Receipt journal is truncated or has an invalid length.");
    }

    private static FileStream OpenExclusive(string path, FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.WriteThrough
        };
        if (mode == FileMode.CreateNew && !OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFileMode;
        return new FileStream(path, options);
    }

    private static string ValidateTrustedDirectory(string trustedDirectory)
    {
        if (string.IsNullOrWhiteSpace(trustedDirectory) || !Path.IsPathFullyQualified(trustedDirectory))
            throw new ArgumentException("Trusted directory must be an existing absolute path.", nameof(trustedDirectory));

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedDirectory));
        var root = Path.GetPathRoot(fullPath)
            ?? throw new ArgumentException("Trusted directory path is not rooted.", nameof(trustedDirectory));
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Trusted receipt directory contains a symlink or reparse point.");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new DirectoryNotFoundException("Trusted receipt path contains a non-directory component.");
        }
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException("Trusted receipt directory does not exist.");
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(fullPath) != PrivateDirectoryMode)
            throw new UnauthorizedAccessException("Trusted receipt directory must be owner-only (0700).");

        // Windows ACL provisioning, local filesystem selection and protection against
        // same-user/admin modification are the trusted operator's responsibility.
        return fullPath;
    }

    private static void ValidateJournalFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Receipt journal must be a regular non-symlink file.");
    }

    private static void ValidatePrivateFileMode(string path)
    {
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != PrivateFileMode)
            throw new UnauthorizedAccessException("Receipt journal file must be owner-only (0600).");
    }

    private static void ValidateIds(Guid clientId, Guid operationId)
    {
        if (clientId == Guid.Empty)
            throw new ArgumentException("Client ID must be a nonempty opaque GUID.", nameof(clientId));
        if (operationId == Guid.Empty)
            throw new ArgumentException("Operation ID must be a nonempty opaque GUID, not a JSON-RPC ID.", nameof(operationId));
    }

    private void EnsureUsable()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ExecutionReceiptJournal));
        if (_poisoned)
            throw new InvalidOperationException("Receipt journal is poisoned and must be closed.");
    }

    private sealed record Receipt(Guid ClientId, ExecutionReceiptState State);
    private sealed record ParsedRecord(
        ulong Sequence, ExecutionReceiptState State, Guid ClientId, Guid OperationId);
}

internal sealed record ReceiptCapacitySnapshot(int Capacity, int Occupied, int Remaining,
    int Pending, int Completed, int Interrupted);
