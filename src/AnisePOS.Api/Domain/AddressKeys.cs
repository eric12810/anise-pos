namespace AnisePOS.Api.Domain;

public static class AddressKeys
{
    public static string Part(string? value) => string.Join(" ", (value ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    public static string Postcode(string? value) => new(Part(value).Where(c => c != ' ').ToArray());
    public static string Create(string? line1, string? line2, string? city, string? postcode) =>
        string.Join("|", Part(line1), Part(line2), Part(city), Postcode(postcode));
}
