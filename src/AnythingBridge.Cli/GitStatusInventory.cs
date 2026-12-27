using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>One passive entry from Git porcelain v1 with NUL delimiters.</summary>
public sealed record GitStatusEntry(string X, string Y, string Kind, string Path, string? OriginalPath);

/// <summary>A bounded inventory of supplied `git status --porcelain=v1 -z` bytes.</summary>
public sealed record GitStatusInventory(int Version, string Source, IReadOnlyList<GitStatusEntry> Entries)
{
    public const int MaximumInputBytes = 1_048_576;
    public const int MaximumPathBytes = 16_384;
    public const int MaximumRecordCount = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Parses a complete, bounded porcelain v1 -z capture without filesystem access.</summary>
    public static GitStatusInventory ParsePorcelainV1Z(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumInputBytes)
            throw new FormatException("Git status inventory input exceeds the size limit.");

        var entries = new List<GitStatusEntry>();
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (entries.Count >= MaximumRecordCount)
                throw new FormatException("Git status inventory contains too many records.");
            var end = bytes[offset..].IndexOf((byte)0);
            if (end < 0)
                throw new FormatException("Git status inventory contains a truncated record.");
            var token = bytes.Slice(offset, end);
            offset += end + 1;
            if (token.Length < 4 || token[2] != (byte)' ')
                throw new FormatException("Git status inventory contains an unsupported status entry.");

            var x = (char)token[0];
            var y = (char)token[1];
            var kind = "tracked";
            if (x == '?' && y == '?') kind = "untracked";
            else if (x == '!' && y == '!') kind = "ignored";
            else if (!IsValidStatusPair(x, y))
                throw new FormatException("Git status inventory contains an unsupported status entry.");

            var path = DecodePath(token[3..]);
            string? originalPath = null;
            if (x is 'R' or 'C' || y is 'R' or 'C')
            {
                if (offset >= bytes.Length)
                    throw new FormatException("Git status inventory contains a truncated rename/copy entry.");
                var originalEnd = bytes[offset..].IndexOf((byte)0);
                if (originalEnd < 0)
                    throw new FormatException("Git status inventory contains a truncated rename/copy entry.");
                originalPath = DecodePath(bytes.Slice(offset, originalEnd));
                offset += originalEnd + 1;
            }

            if (!destinations.Add(path))
                throw new FormatException("Git status inventory contains a duplicate destination path.");
            entries.Add(new(x.ToString(), y.ToString(), kind, path, originalPath));
        }

        return new(1, "git status --porcelain=v1 -z", entries);
    }

    // Exact git-status(1) porcelain v1 XY table:
    // tracked: " A/M/D/T/R/C"; "M/T/A/R/C" followed by space/M/T/D; "D ";
    // unmerged: DD, AU, UD, UA, DU, AA, UU (?? and !! are handled separately).
    private static bool IsValidStatusPair(char x, char y) => (x, y) switch
    {
        (' ', 'A' or 'M' or 'D' or 'T' or 'R' or 'C') => true,
        ('M' or 'T' or 'A' or 'R' or 'C', ' ' or 'M' or 'T' or 'D') => true,
        ('D', ' ') => true,
        ('D', 'D') or ('A', 'U') or ('U', 'D') or ('U', 'A') or ('D', 'U') or ('A', 'A') or ('U', 'U') => true,
        _ => false
    };

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    });

    private static string DecodePath(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaximumPathBytes)
            throw new FormatException("Git status inventory contains an invalid or oversized path.");
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new FormatException("Git status inventory contains a non-UTF-8 path."); }
    }
}
