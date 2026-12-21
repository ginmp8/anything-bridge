using AnythingBridge;

internal static class SyntheticCliExampleInventoryTests
{
    internal static void Run(Action<bool, string> check)
    {
        const string ExpectedSchema = """{"schemaVersion":1,"authority":"inventory-only","authorization":false,"commandName":"synthetic.summary","inputSchema":{"type":"object","additionalProperties":false,"properties":{"label":{"type":"string","minLength":1,"maxLength":40},"includeArchived":{"type":"boolean"},"maximumItems":{"type":"integer","minimum":1,"maximum":20}},"required":["label"]}}""";

        check(SyntheticCliExampleInventory.ToJson() == ExpectedSchema,
            "synthetic CLI input schema is exact, closed, inventory-only, and unauthorized");

        check(SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"quarterly","includeArchived":false,"maximumItems":5}""",
                out var validError) && validError == SyntheticCliExampleValidationError.None,
            "structurally valid synthetic input is accepted without execution authority");

        check(SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"\uD83D\uDE00"}""",
                out var surrogatePairError) && surrogatePairError == SyntheticCliExampleValidationError.None,
            "valid surrogate pair is accepted as one label character");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"\uD800"}""",
                out var loneSurrogateValueError) && loneSurrogateValueError == SyntheticCliExampleValidationError.InvalidArguments,
            "lone surrogate in a string is reported as invalid arguments");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"x","\uD800":true}""",
                out var loneSurrogateNameError) && loneSurrogateNameError == SyntheticCliExampleValidationError.InvalidArguments,
            "lone surrogate in a property name is reported as invalid arguments");

        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":12}""",
                out var wrongTypeError) && wrongTypeError == SyntheticCliExampleValidationError.WrongTypeOrBounds,
            "wrong flag type is rejected");
        var overlongLabelArguments = "{\"label\":\"" + new string('x', 41) + "\"}";
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                overlongLabelArguments,
                out var labelLengthError) && labelLengthError == SyntheticCliExampleValidationError.WrongTypeOrBounds,
            "string length above the schema bound is rejected");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"includeArchived":true}""",
                out var missingRequiredError) && missingRequiredError == SyntheticCliExampleValidationError.MissingRequiredFlag,
            "missing required flag is rejected");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"quarterly","maximumItems":21}""",
                out var boundsError) && boundsError == SyntheticCliExampleValidationError.WrongTypeOrBounds,
            "bounded integer outside the schema range is rejected");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"quarterly","maximumItems":0}""",
                out var minimumBoundsError) && minimumBoundsError == SyntheticCliExampleValidationError.WrongTypeOrBounds,
            "bounded integer below the schema minimum is rejected");

        bool AcceptNumber(string number) => SyntheticCliExampleInventory.TryValidateArguments(
            SyntheticCliExampleInventory.CommandName,
            "{\"label\":\"x\",\"maximumItems\":" + number + "}",
            out var numberError) && numberError == SyntheticCliExampleValidationError.None;
        bool RejectNumber(string number) => !SyntheticCliExampleInventory.TryValidateArguments(
            SyntheticCliExampleInventory.CommandName,
            "{\"label\":\"x\",\"maximumItems\":" + number + "}",
            out var numberError) && numberError == SyntheticCliExampleValidationError.WrongTypeOrBounds;

        check(AcceptNumber("1.000e1") && AcceptNumber("0.10e1") && AcceptNumber("20.0") &&
              AcceptNumber("1.0000000000000000000000000000"),
            "mathematically integral decimal and exponent forms remain valid");
        check(AcceptNumber("1e+" + new string('0', 64) + "1"),
            "leading zeroes in a bounded exponent are handled exactly");
        check(RejectNumber("1.00000000000000000000000000001") &&
              RejectNumber("2.00000000000000000000000000001") && RejectNumber("1.1"),
            "fractional neighbors are not rounded into accepted integers");
        check(RejectNumber("1e9999") && RejectNumber("1e-9999"),
            "exponents outside the bounded integer range are rejected safely");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"quarterly","shell":"echo secret-value"}""",
                out var unknownFlagError) && unknownFlagError == SyntheticCliExampleValidationError.UnknownFlag,
            "extra flag is rejected without reflecting the submitted value");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                SyntheticCliExampleInventory.CommandName,
                """{"label":"first","label":"secret-value"}""",
                out var duplicateFlagError) && duplicateFlagError == SyntheticCliExampleValidationError.DuplicateFlag,
            "duplicate flag is rejected without reflecting either submitted value");
        check(!SyntheticCliExampleInventory.TryValidateArguments(
                "synthetic.unknown",
                """{"label":"quarterly"}""",
                out var unknownCommandError) && unknownCommandError == SyntheticCliExampleValidationError.UnknownCommand,
            "unknown synthetic command is rejected without echoing it");
    }
}
