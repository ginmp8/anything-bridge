using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>One bounded entry from an explicitly supplied git diff --numstat -z capture.</summary>
public sealed record GitNumstatEntry(long? AddedLines, long? DeletedLines, string? Path, string? OldPath, string? NewPath)
{
    public bool IsBinary => AddedLines is null;
    public bool HasPairedPaths => OldPath is not null;
}

/// <summary>A passive inventory of supplied Git change statistics.</summary>
public sealed record GitNumstatInventory(int Version, string Source, IReadOnlyList<GitNumstatEntry> Entries,
    int TotalEntryCount, long? TotalAddedLines, long? TotalDeletedLines, int TextEntryCount, int BinaryEntryCount)
{
    public const int MaximumInputBytes = 1_048_576;
    public const int MaximumRecordCount = 4096;
    public const int MaximumPathBytes = 16_384;
    public const string SourceFormat = "git diff --numstat -z";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static GitNumstatInventory ParseNumstatZ(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumInputBytes) throw new FormatException("Git numstat inventory input exceeds the size limit.");
        var entries = new List<GitNumstatEntry>();
        // Path ownership is destination scoped: a copy source may feed several
        // destinations and may also appear as a destination in another record.
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        long addedTotal = 0, deletedTotal = 0;
        var textCount = 0;
        var binaryCount = 0;
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (entries.Count >= MaximumRecordCount) throw new FormatException("Git numstat inventory contains too many records.");
            var tab1 = bytes[offset..].IndexOf((byte)'\t');
            if (tab1 <= 0) throw new FormatException("Git numstat inventory contains an invalid record.");
            var additions = ParseCount(bytes.Slice(offset, tab1));
            offset += tab1 + 1;
            var tab2 = bytes[offset..].IndexOf((byte)'\t');
            if (tab2 <= 0) throw new FormatException("Git numstat inventory contains an invalid record.");
            var deletions = ParseCount(bytes.Slice(offset, tab2));
            offset += tab2 + 1;
            if ((additions is null) != (deletions is null)) throw new FormatException("Git numstat inventory contains mixed binary counts.");

            string? path;
            string? oldPath = null;
            string? newPath = null;
            if (offset < bytes.Length && bytes[offset] == 0)
            {
                offset++;
                oldPath = ReadPath(bytes, ref offset);
                newPath = ReadPath(bytes, ref offset);
                if (StringComparer.Ordinal.Equals(oldPath, newPath))
                    throw new FormatException("Git numstat inventory contains identical paired paths.");
                if (!destinations.Add(newPath)) throw new FormatException("Git numstat inventory contains a duplicate destination path.");
            }
            else
            {
                path = ReadPath(bytes, ref offset);
                if (!destinations.Add(path)) throw new FormatException("Git numstat inventory contains a duplicate destination path.");
                entries.Add(new(additions, deletions, path, null, null));
                Accumulate(additions, deletions, ref addedTotal, ref deletedTotal, ref textCount, ref binaryCount);
                continue;
            }

            entries.Add(new(additions, deletions, null, oldPath, newPath));
            Accumulate(additions, deletions, ref addedTotal, ref deletedTotal, ref textCount, ref binaryCount);
        }

        return new(1, SourceFormat, entries, entries.Count, addedTotal, deletedTotal, textCount, binaryCount);
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

    private static long? ParseCount(ReadOnlySpan<byte> bytes)
    {
        if (bytes.SequenceEqual("-"u8)) return null;
        if (bytes.Length == 0 || bytes.Length > 19 || (bytes.Length > 1 && bytes[0] == (byte)'0'))
            throw new FormatException("Git numstat inventory contains a noncanonical count.");
        long value = 0;
        foreach (var b in bytes)
        {
            if (b is < (byte)'0' or > (byte)'9') throw new FormatException("Git numstat inventory contains an invalid count.");
            var digit = b - (byte)'0';
            try { value = checked(value * 10 + digit); }
            catch (OverflowException) { throw new FormatException("Git numstat inventory count overflows."); }
        }
        return value;
    }

    private static string ReadPath(ReadOnlySpan<byte> bytes, ref int offset)
    {
        var end = bytes[offset..].IndexOf((byte)0);
        if (end <= 0 || end > MaximumPathBytes) throw new FormatException("Git numstat inventory contains a truncated or invalid path.");
        string path;
        try { path = StrictUtf8.GetString(bytes.Slice(offset, end)); }
        catch (DecoderFallbackException) { throw new FormatException("Git numstat inventory contains a non-UTF-8 path."); }
        offset += end + 1;
        return path;
    }

    private static void Accumulate(long? added, long? deleted, ref long addedTotal, ref long deletedTotal, ref int textCount, ref int binaryCount)
    {
        if (added is null) { binaryCount++; return; }
        try { addedTotal = checked(addedTotal + added.Value); deletedTotal = checked(deletedTotal + deleted!.Value); }
        catch (OverflowException) { throw new FormatException("Git numstat inventory total overflows."); }
        textCount++;
    }
}
