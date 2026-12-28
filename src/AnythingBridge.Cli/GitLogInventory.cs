using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AnythingBridge;

/// <summary>One entry in an explicitly supplied, bounded Git log capture.</summary>
public sealed record GitLogEntry(string ObjectId, IReadOnlyList<string> Parents, long CommitterTimestamp, string Subject);

/// <summary>A passive inventory of Git commit metadata. It does not establish complete history or identity.</summary>
public sealed record GitLogInventory(int Version, string Source, IReadOnlyList<GitLogEntry> Entries)
{
    public const int MaximumInputBytes = 1_048_576;
    public const int MaximumRecordCount = 4096;
    public const int MaximumParentCount = 2;
    public const int MaximumSubjectBytes = 16_384;
    public const string SourceFormat = "git log --no-color --no-decorate --encoding=UTF-8 -z --format=tformat:%H%x00%P%x00%ct%x00%s";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Parses complete tformat NUL-delimited records without filesystem or Git access.</summary>
    public static GitLogInventory ParseTformatZ(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumInputBytes) throw new FormatException("Git log inventory input exceeds the size limit.");
        var entries = new List<GitLogEntry>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        int? identityLength = null;
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (entries.Count == MaximumRecordCount) throw new FormatException("Git log inventory contains too many records.");
            var id = ReadField(bytes, ref offset, "object identity");
            if (id.Length is not (40 or 64) || !IsLowerHex(id)) throw new FormatException("Git log inventory contains an invalid object identity.");
            identityLength ??= id.Length;
            if (id.Length != identityLength || !identities.Add(id)) throw new FormatException("Git log inventory contains inconsistent or duplicate identities.");

            var parentsText = ReadField(bytes, ref offset, "parent list");
            var parents = parentsText.Length == 0 ? Array.Empty<string>() : parentsText.Split(' ');
            if (parents.Length > MaximumParentCount) throw new FormatException("Git log inventory contains too many parents.");
            foreach (var parent in parents)
                if (parent.Length != id.Length || !IsLowerHex(parent)) throw new FormatException("Git log inventory contains an invalid parent identity.");

            var timestampText = ReadField(bytes, ref offset, "committer timestamp");
            if (!long.TryParse(timestampText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var timestamp) ||
                !string.Equals(timestampText, timestamp.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new FormatException("Git log inventory contains an invalid committer timestamp.");
            var subjectBytes = ReadFieldBytes(bytes, ref offset, "subject");
            if (subjectBytes.Length > MaximumSubjectBytes) throw new FormatException("Git log inventory subject exceeds the size limit.");
            string subject;
            try { subject = StrictUtf8.GetString(subjectBytes); }
            catch (DecoderFallbackException) { throw new FormatException("Git log inventory contains a non-UTF-8 subject."); }
            entries.Add(new(id, parents, timestamp, subject));
        }
        return new(1, SourceFormat, entries);
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

    private static string ReadField(ReadOnlySpan<byte> bytes, ref int offset, string name)
    {
        var field = ReadFieldBytes(bytes, ref offset, name);
        try { return StrictUtf8.GetString(field); }
        catch (DecoderFallbackException) { throw new FormatException($"Git log inventory contains a non-UTF-8 {name}."); }
    }

    private static ReadOnlySpan<byte> ReadFieldBytes(ReadOnlySpan<byte> bytes, ref int offset, string name)
    {
        var end = bytes[offset..].IndexOf((byte)0);
        if (end < 0) throw new FormatException($"Git log inventory contains a truncated {name}.");
        var field = bytes.Slice(offset, end);
        offset += end + 1;
        return field;
    }

    private static bool IsLowerHex(string value) => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
