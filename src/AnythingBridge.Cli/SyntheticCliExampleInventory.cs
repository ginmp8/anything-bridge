using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnythingBridge;

internal enum SyntheticCliExampleValidationError
{
    None,
    UnknownCommand,
    InvalidArguments,
    MissingRequiredFlag,
    WrongTypeOrBounds,
    UnknownFlag,
    DuplicateFlag
}

/// <summary>
/// Describes one inert synthetic CLI example and validates its input shape offline.
/// It contains no executable identity, argv mapping, or dispatch behavior.
/// </summary>
internal static class SyntheticCliExampleInventory
{
    internal const string CommandName = "synthetic.summary";
    internal const string InventoryOnlyAuthority = "inventory-only";

    private const int MaximumJsonCharacters = 4096;
    // An exponent beyond this cap cannot be offset by the at most 4096
    // mantissa characters in one accepted input.
    private const int MaximumExponentMagnitude = (MaximumJsonCharacters * 2) + 1;
    private const int MaximumLabelLength = 40;
    private const int MinimumItems = 1;
    private const int MaximumItems = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly SchemaDescriptor Descriptor = new(
        1,
        InventoryOnlyAuthority,
        false,
        CommandName,
        new InputSchema(
            "object",
            false,
            new Dictionary<string, InputProperty>(StringComparer.Ordinal)
            {
                ["label"] = new("string", MinLength: 1, MaxLength: MaximumLabelLength),
                ["includeArchived"] = new("boolean"),
                ["maximumItems"] = new("integer", Minimum: MinimumItems, Maximum: MaximumItems)
            },
            ["label"]));

    internal static string ToJson() => JsonSerializer.Serialize(Descriptor, JsonOptions);

    /// <summary>Validates only the closed synthetic example input schema; it never executes or maps it.</summary>
    internal static bool TryValidateArguments(
        string? commandName,
        string? argumentsJson,
        out SyntheticCliExampleValidationError error)
    {
        error = SyntheticCliExampleValidationError.None;
        if (!string.Equals(commandName, CommandName, StringComparison.Ordinal))
        {
            error = SyntheticCliExampleValidationError.UnknownCommand;
            return false;
        }

        if (argumentsJson is null || argumentsJson.Length > MaximumJsonCharacters)
        {
            error = SyntheticCliExampleValidationError.InvalidArguments;
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = SyntheticCliExampleValidationError.InvalidArguments;
                return false;
            }

            return TryValidateObject(root, out error);
        }
        catch (JsonException)
        {
            error = SyntheticCliExampleValidationError.InvalidArguments;
            return false;
        }
    }

    private static bool TryValidateObject(
        JsonElement root,
        out SyntheticCliExampleValidationError error)
    {
        error = SyntheticCliExampleValidationError.None;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var labelSeen = false;
        foreach (var property in root.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException)
            {
                error = SyntheticCliExampleValidationError.InvalidArguments;
                return false;
            }

            if (!names.Add(name))
            {
                error = SyntheticCliExampleValidationError.DuplicateFlag;
                return false;
            }

            switch (name)
            {
                case "label":
                    labelSeen = true;
                    if (!IsValidLabel(property.Value, out var invalidStringEncoding))
                    {
                        error = invalidStringEncoding
                            ? SyntheticCliExampleValidationError.InvalidArguments
                            : SyntheticCliExampleValidationError.WrongTypeOrBounds;
                        return false;
                    }
                    break;

                case "includeArchived":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        error = SyntheticCliExampleValidationError.WrongTypeOrBounds;
                        return false;
                    }
                    break;

                case "maximumItems":
                    if (!TryReadBoundedInteger(property.Value, out _))
                    {
                        error = SyntheticCliExampleValidationError.WrongTypeOrBounds;
                        return false;
                    }
                    break;

                default:
                    error = SyntheticCliExampleValidationError.UnknownFlag;
                    return false;
            }
        }

        if (!labelSeen)
        {
            error = SyntheticCliExampleValidationError.MissingRequiredFlag;
            return false;
        }

        return true;
    }

    private static bool TryReadBoundedInteger(JsonElement element, out int value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number)
            return false;

        var raw = element.GetRawText();
        if (raw.Length == 0 || raw.Length > MaximumJsonCharacters || raw[0] == '-')
            return false;

        var exponentIndex = raw.IndexOf('e');
        if (exponentIndex < 0)
            exponentIndex = raw.IndexOf('E');
        var mantissaEnd = exponentIndex < 0 ? raw.Length : exponentIndex;
        var decimalIndex = raw.IndexOf('.');
        if (decimalIndex >= mantissaEnd)
            decimalIndex = -1;

        var digits = new char[mantissaEnd - (decimalIndex < 0 ? 0 : 1)];
        var digitCount = 0;
        var fractionalDigitCount = 0;
        var fractionalPart = false;
        for (var index = 0; index < mantissaEnd; index++)
        {
            var current = raw[index];
            if (current == '.')
            {
                fractionalPart = true;
                continue;
            }

            digits[digitCount++] = current;
            if (fractionalPart)
                fractionalDigitCount++;
        }

        if (!TryReadSaturatedExponent(raw, exponentIndex, out var exponent))
            return false;

        var significantStart = 0;
        while (significantStart < digitCount && digits[significantStart] == '0')
            significantStart++;
        if (significantStart == digitCount)
            return false;

        var scale = exponent - fractionalDigitCount;
        var significantEnd = digitCount;
        var appendedZeros = 0;
        if (scale < 0)
        {
            var removedDigits = -scale;
            var trailingZeros = 0;
            while (significantEnd > significantStart && digits[significantEnd - 1] == '0')
            {
                trailingZeros++;
                significantEnd--;
            }

            if (removedDigits > trailingZeros)
                return false;
            significantEnd = digitCount - removedDigits;
        }
        else
        {
            appendedZeros = scale;
        }

        var resultDigitCount = significantEnd - significantStart + appendedZeros;
        if (resultDigitCount is < 1 or > 2)
            return false;

        var result = 0;
        for (var index = significantStart; index < significantEnd; index++)
            result = (result * 10) + (digits[index] - '0');
        for (var index = 0; index < appendedZeros; index++)
            result *= 10;

        if (result < MinimumItems || result > MaximumItems)
            return false;

        value = result;
        return true;
    }

    private static bool TryReadSaturatedExponent(string raw, int exponentIndex, out int exponent)
    {
        exponent = 0;
        if (exponentIndex < 0)
            return true;

        var index = exponentIndex + 1;
        var negative = false;
        if (index < raw.Length && raw[index] is '+' or '-')
        {
            negative = raw[index] == '-';
            index++;
        }

        var magnitude = 0;
        for (; index < raw.Length; index++)
        {
            var digit = raw[index] - '0';
            if (magnitude > (MaximumExponentMagnitude - digit) / 10)
            {
                magnitude = MaximumExponentMagnitude;
                continue;
            }

            magnitude = Math.Min(MaximumExponentMagnitude, (magnitude * 10) + digit);
        }

        exponent = negative ? -magnitude : magnitude;
        return true;
    }

    private static bool IsValidLabel(JsonElement element, out bool invalidStringEncoding)
    {
        invalidStringEncoding = false;
        if (element.ValueKind != JsonValueKind.String)
            return false;

        string? label;
        try
        {
            label = element.GetString();
        }
        catch (InvalidOperationException)
        {
            invalidStringEncoding = true;
            return false;
        }
        if (label is null)
            return false;

        var runeCount = 0;
        foreach (var _ in label.EnumerateRunes())
        {
            runeCount++;
            if (runeCount > MaximumLabelLength)
                return false;
        }

        return runeCount > 0;
    }

    private sealed record SchemaDescriptor(
        int SchemaVersion,
        string Authority,
        bool Authorization,
        string CommandName,
        InputSchema InputSchema);

    private sealed record InputSchema(
        string Type,
        bool AdditionalProperties,
        IReadOnlyDictionary<string, InputProperty> Properties,
        IReadOnlyList<string> Required);

    private sealed record InputProperty(
        string Type,
        int? MinLength = null,
        int? MaxLength = null,
        int? Minimum = null,
        int? Maximum = null);
}
