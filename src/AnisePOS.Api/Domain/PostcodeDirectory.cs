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
    public static string ForStored(string? value) => value is TelephoneManual or WebsiteManual or LocalSuggestion or GooglePlaces
        ? value : Unknown;
    public static string ForPosOrder(string? submitted, string? stored, bool existingAddress)
        => existingAddress ? ForStored(stored) : ForPos(submitted);
    public static bool CanLearn(string? value) => value is TelephoneManual or WebsiteManual;
    public static string ForCustomerEdit(string? stored, bool addressChanged, bool independentlyEntered)
    {
        var previous = ForStored(stored);
        if (!addressChanged) return previous;
        if (independentlyEntered) return TelephoneManual;
        // The old manual marker cannot describe newly changed street/postcode details.
        return previous is GooglePlaces or LocalSuggestion ? previous : Unknown;
    }
}

public enum DirectoryLearningResult { Rejected, Inserted, Existing, Suppressed, Failed }

public static class PostcodeDirectory
{
    private static readonly Regex StreetCharacters = new(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .'&/-]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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
        var display = Regex.Replace(value.Normalize(NormalizationForm.FormKC).Replace('’', '\'').Replace('–', '-').Replace('‑', '-').Trim(), @"\s+", " ");
        if (display.Length is < 3 or > 120 || !StreetCharacters.IsMatch(display) ||
            Regex.IsMatch(display, @"^(flat|apartment|apt|unit|floor|room|suite|studio)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            (char.IsDigit(display[0]) && !Regex.IsMatch(display, @"^\d+(st|nd|rd|th)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))) return null;
        return (display, display.ToUpperInvariant());
    }

    public static bool TryCandidate(string? address, out (string Postcode, string Street, string Key) candidate)
        => TryCandidate(address, out candidate, out _);

    public static bool TryCandidate(string? address, out (string Postcode, string Street, string Key) candidate,
        out StreetCandidateRejection rejection)
    {
        candidate = default;
        rejection = StreetCandidateRejection.MissingStreetInformation;
        string? postcodeText;
        string? line1;
        string? line2;
        if (address?.Contains('\n') == true)
        {
            var lines = address.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length is < 2 or > 3) { rejection = StreetCandidateRejection.AmbiguousAddress; return false; }
            postcodeText = lines[0];
            line1 = lines[1];
            line2 = lines.Length == 3 ? lines[2] : null;
        }
        else
        {
            // Website cash order retries retain a comma-separated address snapshot.
            var parts = address?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts is not { Length: >= 2 and <= 4 })
            {
                rejection = string.IsNullOrWhiteSpace(address) ? StreetCandidateRejection.MissingStreetInformation : StreetCandidateRejection.AmbiguousAddress;
                return false;
            }
            postcodeText = parts[^1];
            line1 = parts.Length == 2 ? parts[0] : string.Join(", ", parts[..^2]);
            line2 = parts.Length == 2 ? null : parts[^2];
        }
        var postcode = FormatPostcode(postcodeText);
        if (postcode is null) { rejection = StreetCandidateRejection.InvalidPostcode; return false; }
        if (line1 is null || line1.Length > 150 || line1.Any(char.IsControl) ||
            line2 is { Length: > 150 } || line2?.Any(char.IsControl) == true)
        {
            rejection = StreetCandidateRejection.InvalidStreetFormat;
            return false;
        }
        if (!StreetNameExtractor.TryExtract(line1, line2, out var street, out rejection)) return false;
        candidate = (postcode, street.Display, street.Key);
        return true;
    }

    // Both callers invoke this only after their address or order transaction commits.
    public static Task<DirectoryLearningResult> LearnAfterOrderAsync(IServiceScopeFactory scopes, string? address, string? provenance,
        IConfiguration config, ILogger logger, CancellationToken ct = default)
        => LearnAfterCommitAsync(scopes, address, provenance, config, logger, "Order", ct);

    public static Task<DirectoryLearningResult> LearnAfterSaveAsync(IServiceScopeFactory scopes, string? address, string? provenance,
        IConfiguration config, ILogger logger, CancellationToken ct = default)
        => LearnAfterCommitAsync(scopes, address, provenance, config, logger, "SaveAddress", ct);

    // Captured before Google is opened. The final saved address must agree on both
    // postcode and street; Google fields are only compared, never used as learning input.
    public static string? IndependentBeforeGoogleCandidate(string? finalAddress, string? independentAddress, string? provenance)
    {
        if (provenance != AddressProvenance.GooglePlaces ||
            !TryCandidate(independentAddress, out var supplied) ||
            !TryCandidate(finalAddress, out var final) ||
            AddressKeys.Postcode(supplied.Postcode) != AddressKeys.Postcode(final.Postcode) ||
            supplied.Key != final.Key) return null;
        return independentAddress;
    }

    public static bool WasManuallyCorrected(string postcode, string streetKey,
        IEnumerable<(string? Previous, string? Current)> edits)
    {
        var postcodeKey = AddressKeys.Postcode(postcode);
        foreach (var (previous, current) in edits)
        {
            var before = previous?.Split(" | ");
            var after = current?.Split(" | ");
            if (before is not { Length: >= 2 } || after is not { Length: >= 2 }) continue;
            var oldPostcode = FormatPostcode(before[0]);
            var oldStreet = NormalizeStreet(before[1]);
            var newStreet = NormalizeStreet(after[1]);
            if (oldPostcode is not null && AddressKeys.Postcode(oldPostcode) == postcodeKey &&
                oldStreet?.Key == streetKey && newStreet is not null && oldStreet.Value.Key != newStreet.Value.Key)
                return true;
        }
        return false;
    }

    public static async Task<DirectoryLearningResult> LearnIndependentBeforeGoogleAsync(IServiceScopeFactory scopes,
        string? finalAddress, string? independentAddress, string? provenance,
        IConfiguration config, ILogger logger, CancellationToken ct = default)
    {
        try
        {
            var source = IndependentBeforeGoogleCandidate(finalAddress, independentAddress, provenance);
            return source is null ? DirectoryLearningResult.Rejected
                : await LearnAfterCommitAsync(scopes, source, AddressProvenance.TelephoneManual, config, logger,
                    "IndependentBeforeGoogle", ct);
        }
        catch (Exception error)
        {
            logger.LogWarning("Independent postcode candidate skipped after successful commit: {ErrorType}", error.GetType().Name);
            return DirectoryLearningResult.Failed;
        }
    }

    private static async Task<DirectoryLearningResult> LearnAfterCommitAsync(IServiceScopeFactory scopes, string? address, string? provenance,
        IConfiguration config, ILogger logger, string origin, CancellationToken ct)
    {
        try
        {
            if (!config.GetValue("PostcodeDirectory:Enabled", true)) return DirectoryLearningResult.Rejected;
            if (!AddressProvenance.CanLearn(provenance))
            {
                logger.LogInformation("Postcode directory learning skipped: {Reason} {Origin}", StreetCandidateRejection.IneligibleAddressProvenance, origin);
                return DirectoryLearningResult.Rejected;
            }
            if (!TryCandidate(address, out var candidate, out var rejection))
            {
                logger.LogInformation("Postcode directory learning skipped: {Reason} {Origin}", rejection, origin);
                return DirectoryLearningResult.Rejected;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AniseDbContext>();
            db.Database.SetCommandTimeout(2);
            var key = AddressKeys.Postcode(candidate.Postcode);
            var prefix = candidate.Postcode + " | ";
            var corrections = await db.PostcodeStreetAudits.AsNoTracking()
                .Where(x => x.Action == "Edit" && x.PreviousValue != null && x.PreviousValue.StartsWith(prefix))
                .Select(x => new { x.PreviousValue, x.NewValue }).ToListAsync(timeout.Token);
            if (WasManuallyCorrected(candidate.Postcode, candidate.Key,
                corrections.Select(x => (x.PreviousValue, x.NewValue))))
            {
                logger.LogInformation("Postcode directory learning skipped: {Reason} {Origin}",
                    StreetCandidateRejection.ManagementCorrection, origin);
                return DirectoryLearningResult.Rejected;
            }
            var now = DateTimeOffset.UtcNow;
            var newId = Guid.NewGuid();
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
                    VALUES ({newId}, {candidate.Postcode}, {key}, {candidate.Street}, {candidate.Key},
                            {provenance}, 1, {now}, {now}, 0, {now});
                COMMIT TRANSACTION;
                """, timeout.Token);
            var row = await db.PostcodeStreets.AsNoTracking()
                .Where(x => x.NormalizedPostcode == key && x.NormalizedStreetName == candidate.Key)
                .Select(x => new { x.Id, x.IsSuppressed }).SingleAsync(timeout.Token);
            var outcome = row.Id == newId ? DirectoryLearningResult.Inserted
                : row.IsSuppressed ? DirectoryLearningResult.Suppressed : DirectoryLearningResult.Existing;
            logger.LogInformation("Postcode directory learning {Outcome} {Origin}", outcome, origin);
            return outcome;
        }
        catch (Exception error)
        {
            logger.LogWarning("Postcode directory learning skipped after a successful commit: {Reason} {Origin} {ErrorType}",
                StreetCandidateRejection.DatabaseLearningFailure, origin, error.GetType().Name);
            return DirectoryLearningResult.Failed;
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
