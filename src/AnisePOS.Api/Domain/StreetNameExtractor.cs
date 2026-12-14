using System.Text.RegularExpressions;

namespace AnisePOS.Api.Domain;

public enum StreetCandidateRejection
{
    None,
    InvalidPostcode,
    MissingStreetInformation,
    AmbiguousAddress,
    InvalidStreetFormat,
    IneligibleAddressProvenance,
    ManagementCorrection,
    DatabaseLearningFailure
}

// Pure address-line interpretation. The customer's saved address is never rewritten.
public static class StreetNameExtractor
{
    private static readonly Regex Unit = new(@"^(?:(?:flat|apartment|apt|unit|room|suite|studio|floor)\s+(?:[\p{L}\p{N}]+(?:[-/][\p{L}\p{N}]+)?)|(?:(?:ground|first|second|third|fourth|fifth|top|basement|\d+(?:st|nd|rd|th))\s+floor))(?:\s*[,;:]\s*|\s+|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HouseNumber = new(@"^(?<number>\d+[A-Za-z]?(?:\s*(?:[-–/]|to)\s*\d+[A-Za-z]?)?)(?:\s+|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BareHouseNumber = new(@"^\d+[A-Za-z]?(?:\s*(?:[-–/]|to)\s*\d+[A-Za-z]?)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OrdinalStreet = new(@"^\d+(?:st|nd|rd|th)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StreetSuffix = new(@"\b(?:road|rd|street|st|avenue|ave|lane|ln|drive|dr|close|crescent|terrace|square|walk|mews|parade|grove|broadway|hill|way|row|quay|embankment)\.?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AmbiguousSuffix = new(@"\b(?:court|gardens|place)\.?$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BuildingSuffix = new(@"\b(?:house|apartments|mansions|building|tower|lodge|chambers|heights|block)\.?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly record struct Part(string Display, string Key, bool Numbered, bool StrongSuffix, bool AmbiguousSuffix);

    public static bool TryExtract(string? line1, string? line2, out (string Display, string Key) street,
        out StreetCandidateRejection rejection)
    {
        street = default;
        rejection = StreetCandidateRejection.MissingStreetInformation;
        var parts = new List<Part>();
        var separateNumber = false;
        var invalid = false;
        foreach (var line in new[] { line1, line2 })
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            foreach (var fragment in line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var value = fragment.Trim();
                // Unit details may precede a street on the same line.
                while (true)
                {
                    var unit = Unit.Match(value);
                    if (!unit.Success) break;
                    value = value[unit.Length..].Trim();
                }
                if (value.Length == 0) continue;
                if (BareHouseNumber.IsMatch(value))
                {
                    separateNumber = true;
                    continue;
                }
                var numbered = false;
                if (!OrdinalStreet.IsMatch(value))
                {
                    var number = HouseNumber.Match(value);
                    if (number.Success)
                    {
                        numbered = true;
                        value = value[number.Length..].Trim();
                    }
                }
                if (value.Length == 0) { separateNumber = true; continue; }
                var normalized = PostcodeDirectory.NormalizeStreet(value);
                if (normalized is null) { invalid = true; continue; }
                if (BuildingSuffix.IsMatch(normalized.Value.Display)) continue;
                parts.Add(new(normalized.Value.Display, normalized.Value.Key, numbered,
                    StreetSuffix.IsMatch(normalized.Value.Display), AmbiguousSuffix.IsMatch(normalized.Value.Display)));
            }
        }

        var strong = parts.Where(p => p.StrongSuffix).DistinctBy(p => p.Key).ToArray();
        if (strong.Length == 1) { street = (strong[0].Display, strong[0].Key); rejection = StreetCandidateRejection.None; return true; }
        if (strong.Length > 1 || parts.Any(p => p.AmbiguousSuffix))
        {
            rejection = StreetCandidateRejection.AmbiguousAddress;
            return false;
        }
        var possible = parts.GroupBy(p => p.Key).ToArray();
        if (possible.Length == 1 && (possible[0].Any(p => p.Numbered) || separateNumber))
        {
            street = (possible[0].First().Display, possible[0].Key);
            rejection = StreetCandidateRejection.None;
            return true;
        }
        rejection = possible.Length > 1 ? StreetCandidateRejection.AmbiguousAddress
            : invalid ? StreetCandidateRejection.InvalidStreetFormat : StreetCandidateRejection.MissingStreetInformation;
        return false;
    }
}
