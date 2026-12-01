using System.Text;
using System.Text.RegularExpressions;
using AnisePOS.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AnisePOS.Api.Domain;

public static class AddressProvenance
{
    public const string TelephoneManual = "TelephoneManual";
    public const string WebsiteManual = "WebsiteManual";
    public const string LocalSuggestion = "LocalSuggestion";
    public const string GooglePlaces = "GooglePlaces";
    public const string SavedAddress = "SavedAddress";
    public const string Unknown = "Unknown";

    public static string ForPos(string? value) => value is TelephoneManual or LocalSuggestion or GooglePlaces or SavedAddress
        ? value : Unknown;
    public static bool CanLearn(string? value) => value is TelephoneManual or WebsiteManual;
}

public static class PostcodeDirectory
{
    private static readonly Regex StreetCharacters = new(@"^[\p{L}][\p{L}\p{M}\p{N} .'-]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string? FormatPostcode(string? value)
    {
        if (value is null || value.Length > 20 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != ' ')) return null;
        var compact = AddressKeys.Postcode(value);
        if (!Regex.IsMatch(compact, @"^(GIR0AA|[A-Z]{1,2}[0-9][A-Z0-9]?[0-9][A-Z]{2})$", RegexOptions.CultureInvariant)) return null;
        return compact[..^3] + " " + compact[^3..];
    }

    public static (string Display, string Key)? NormalizeStreet(string? value)
    {
        if (value is null || value.Length > 150 || value.Any(char.IsControl)) return null;
        var display = string.Join(" ", value.Normalize(NormalizationForm.FormKC).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (display.Length is < 3 or > 120 || !StreetCharacters.IsMatch(display) ||
            Regex.IsMatch(display, @"^(flat|apartment|unit|floor|room|suite)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            char.IsDigit(display[0])) return null;
        return (display, display.ToUpperInvariant());
    }

    public static bool TryCandidate(string? address, out (string Postcode, string Street, string Key) candidate)
    {
        candidate = default;
        if (!CustomerManagement.TryParseAddress(address, out var parsed))
        {
            // Website cash orders retain a comma-separated address snapshot. Only the
            // unambiguous three-part form is eligible on an idempotent retry.
            var parts = address?.Split(',', StringSplitOptions.TrimEntries);
            if (parts is not { Length: 3 } || parts.Any(string.IsNullOrWhiteSpace)) return false;
            parsed = (parts[2], parts[0], parts[1]);
        }
        if (string.IsNullOrWhiteSpace(parsed.Line1)) return false;
        var postcode = FormatPostcode(parsed.Postcode);
        var street = NormalizeStreet(parsed.Line2);
        if (postcode is null || street is null) return false;
        candidate = (postcode, street.Value.Display, street.Value.Key);
        return true;
    }

    // Called only after the order transaction commits. A directory error cannot undo an order.
    public static async Task LearnAfterOrderAsync(IServiceScopeFactory scopes, string? address, string? provenance,
        IConfiguration config, ILogger logger, CancellationToken ct = default)
    {
        if (!config.GetValue("PostcodeDirectory:Enabled", true) || !AddressProvenance.CanLearn(provenance) ||
            !TryCandidate(address, out var candidate)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AniseDbContext>();
            db.Database.SetCommandTimeout(2);
            var key = AddressKeys.Postcode(candidate.Postcode);
            var now = DateTimeOffset.UtcNow;
            // Key-range lock and unique index serialize concurrent first observations.
            // ConfirmationCount remains 1: repeat orders do not prove independent people.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                IF NOT EXISTS (SELECT 1 FROM dbo.PostcodeStreets WITH (UPDLOCK, HOLDLOCK)
                               WHERE NormalizedPostcode = {key} AND NormalizedStreetName = {candidate.Key})
                    INSERT INTO dbo.PostcodeStreets
                        (Id, Postcode, NormalizedPostcode, StreetName, NormalizedStreetName,
                         DataSource, ConfirmationCount, FirstConfirmedAtUtc, LastConfirmedAtUtc,
                         IsSuppressed, CreatedAtUtc)
                    VALUES ({Guid.NewGuid()}, {candidate.Postcode}, {key}, {candidate.Street}, {candidate.Key},
                            {provenance}, 1, {now}, {now}, 0, {now});
                ELSE
                    UPDATE dbo.PostcodeStreets SET LastConfirmedAtUtc = {now}, UpdatedAtUtc = {now}
                    WHERE NormalizedPostcode = {key} AND NormalizedStreetName = {candidate.Key} AND IsSuppressed = 0;
                COMMIT TRANSACTION;
                """, timeout.Token);
        }
        catch (Exception error)
        {
            logger.LogWarning("Postcode directory learning skipped after a successful order: {ErrorType}", error.GetType().Name);
        }
    }
}

// Anonymous process-local counters. They reset when the POS process restarts.
public sealed class PostcodeDirectoryMetrics
{
    private long requests, matches, selections, googleFallbacks;
    public void Lookup(bool matched) { Interlocked.Increment(ref requests); if (matched) Interlocked.Increment(ref matches); }
    public void Selected() => Interlocked.Increment(ref selections);
    public void GoogleFallback() => Interlocked.Increment(ref googleFallbacks);
    public object Snapshot() { var r = Interlocked.Read(ref requests); var m = Interlocked.Read(ref matches); return new {
        lookupRequests = r, lookupMatches = m, localSelections = Interlocked.Read(ref selections),
        googleFallbacks = Interlocked.Read(ref googleFallbacks), matchRate = r == 0 ? 0d : (double)m / r,
        selectionRate = m == 0 ? 0d : Math.Min(1d, (double)Interlocked.Read(ref selections) / m) }; }
}
