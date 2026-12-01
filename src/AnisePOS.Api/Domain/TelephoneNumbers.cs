namespace AnisePOS.Api.Domain;

public static class TelephoneNumbers
{
    // Returns null for absent, incomplete, or unrecognised numbers. No guessed country codes.
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var input = value.Trim();
        if (input.Equals("withheld", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return null;
        if (input.StartsWith("+44 (0)", StringComparison.Ordinal)) input = "+44" + input[7..];
        var compact = new string(input.Where(c => c is not (' ' or '-' or '(' or ')' or '.')).ToArray());
        if (compact.StartsWith("00", StringComparison.Ordinal)) compact = "+" + compact[2..];
        if (compact.Length < 2 || compact.Skip(compact[0] == '+' ? 1 : 0).Any(c => !char.IsAsciiDigit(c))) return null;
        if (compact.StartsWith("+44", StringComparison.Ordinal))
        {
            var national = compact[3..];
            if (national.StartsWith('0')) national = national[1..];
            compact = "0" + national;
        }
        if (compact.StartsWith('0') && !compact.StartsWith("00", StringComparison.Ordinal))
        {
            // UK geographic and mobile numbers require ten national digits after the trunk zero.
            if (compact.Length != 11 || compact[1] is not ('1' or '2' or '3' or '7' or '8' or '9')) return null;
            return "+44" + compact[1..];
        }
        // International numbers must have an explicit + or 00 prefix and fit E.164 length.
        if (!compact.StartsWith('+') || compact.Length is < 9 or > 16 || compact[1] == '0') return null;
        return compact;
    }
}
