using System.Text.Json;
using AnisePOS.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AnisePOS.Api.Domain;

public sealed record HistoricalStreetRecord(string? Address, string? Provenance, string Source,
    bool ValidOrder = true, bool IsDelivery = true, bool PaymentValid = true);
public sealed record RecoveryCandidate(string Postcode, string StreetName, string Key, string[] Sources,
    int SupportingRecords, string Status);
public sealed record RecoveryPreview(int TotalExamined, int EligibleRecords, int UniqueCombinations,
    int ExistingMatches, int NewCombinations, int SuppressedCombinations, int UnknownProvenance,
    int InvalidOrAmbiguous, int OtherExcluded, int CorrectedCombinations, RecoveryCandidate[] Candidates);
public sealed record RecoverySelection(string Postcode, string StreetName);
public sealed record RecoveryRequest(RecoverySelection[]? Candidates);
public sealed record RecoveryResult(int Inserted, int Skipped, int Failed);

public static class HistoricalStreetRecovery
{
    public static string? VerifiedCheckoutAddress(string snapshotJson)
    {
        try
        {
            using var json = JsonDocument.Parse(snapshotJson);
            var root = json.RootElement;
            if (root.TryGetProperty("addressProvenance", out var provenance) &&
                provenance.GetString() == AddressProvenance.WebsiteManual &&
                (root.TryGetProperty("OrderType", out var type) || root.TryGetProperty("orderType", out type)) &&
                type.GetInt32() == (int)OrderType.Delivery &&
                (root.TryGetProperty("DeliveryAddress", out var address) || root.TryGetProperty("deliveryAddress", out address)) &&
                address.ValueKind == JsonValueKind.String)
                return address.GetString();
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    public static RecoveryPreview Analyze(IEnumerable<HistoricalStreetRecord> records,
        IEnumerable<PostcodeStreet> existing, IEnumerable<PostcodeStreetAudit>? audits = null)
    {
        var directory = existing.ToDictionary(x => (x.NormalizedPostcode, x.NormalizedStreetName));
        var corrected = new HashSet<(string, string)>();
        foreach (var audit in audits ?? [])
        {
            if (audit.Action != "Edit" || audit.PreviousValue is null || audit.NewValue is null) continue;
            var before = audit.PreviousValue.Split(" | ");
            var after = audit.NewValue.Split(" | ");
            if (before.Length < 2 || after.Length < 2) continue;
            var oldPostcode = PostcodeDirectory.FormatPostcode(before[0]);
            var oldStreet = PostcodeDirectory.NormalizeStreet(before[1]);
            var newStreet = PostcodeDirectory.NormalizeStreet(after[1]);
            if (oldPostcode is not null && oldStreet is not null && newStreet is not null &&
                oldStreet.Value.Key != newStreet.Value.Key)
                corrected.Add((AddressKeys.Postcode(oldPostcode), oldStreet.Value.Key));
        }
        var found = new Dictionary<(string, string), (string Postcode, string Street, HashSet<string> Sources, int Count)>();
        int examined = 0, eligible = 0, unknown = 0, invalid = 0, excluded = 0;
        foreach (var record in records)
        {
            examined++;
            if (!record.IsDelivery || !record.ValidOrder || !record.PaymentValid) { excluded++; continue; }
            if (!AddressProvenance.CanLearn(record.Provenance))
            {
                if (record.Provenance is null or AddressProvenance.Unknown) unknown++;
                else excluded++;
                continue;
            }
            if ((record.Source == "POS telephone" && record.Provenance != AddressProvenance.TelephoneManual) ||
                (record.Source.StartsWith("Website", StringComparison.Ordinal) && record.Provenance != AddressProvenance.WebsiteManual))
            { excluded++; continue; }
            if (!PostcodeDirectory.TryCandidate(record.Address, out var candidate)) { invalid++; continue; }
            eligible++;
            var key = (AddressKeys.Postcode(candidate.Postcode), candidate.Key);
            if (found.TryGetValue(key, out var value))
            {
                value.Sources.Add(record.Source);
                found[key] = (value.Postcode, value.Street, value.Sources, value.Count + 1);
            }
            else found.Add(key, (candidate.Postcode, candidate.Street, new HashSet<string> { record.Source }, 1));
        }
        var candidates = found.OrderBy(x => x.Key.Item1).ThenBy(x => x.Key.Item2).Select(x =>
        {
            var status = directory.TryGetValue(x.Key, out var row) ? row.IsSuppressed ? "Suppressed" : "Existing"
                : corrected.Contains(x.Key) ? "Corrected" : "New";
            return new RecoveryCandidate(x.Value.Postcode, x.Value.Street, x.Key.Item1 + "|" + x.Key.Item2,
                x.Value.Sources.Order(StringComparer.Ordinal).ToArray(), x.Value.Count, status);
        }).ToArray();
        return new RecoveryPreview(examined, eligible, candidates.Length,
            candidates.Count(x => x.Status == "Existing"), candidates.Count(x => x.Status == "New"),
            candidates.Count(x => x.Status == "Suppressed"), unknown, invalid, excluded,
            candidates.Count(x => x.Status == "Corrected"), candidates);
    }

    public static async Task<RecoveryPreview> PreviewAsync(AniseDbContext db, CancellationToken ct)
    {
        var records = new List<HistoricalStreetRecord>();
        const int batchSize = 500;
        // Only a completed checkout with an explicit manual marker and matching order snapshot
        // can establish missing Stripe order provenance. Legacy snapshots without it remain unknown.
        var verifiedCheckouts = new Dictionary<Guid, string>();
        for (var offset = 0; ; offset += batchSize)
        {
            var batch = await db.WebsiteCheckouts.AsNoTracking().Where(x => x.CompletedOrderId != null)
                .OrderBy(x => x.Id).Skip(offset).Take(batchSize)
                .Select(x => new { x.CompletedOrderId, x.SnapshotJson }).ToListAsync(ct);
            foreach (var checkout in batch)
            {
                var address = VerifiedCheckoutAddress(checkout.SnapshotJson);
                if (address is not null && checkout.CompletedOrderId is { } orderId)
                    verifiedCheckouts[orderId] = address;
            }
            if (batch.Count < batchSize) break;
        }
        for (var offset = 0; ; offset += batchSize)
        {
            var batch = await db.Orders.AsNoTracking().OrderBy(x => x.Id).Skip(offset).Take(batchSize)
                .Select(x => new { x.Id, x.OrderType, x.Status, x.DeliveryAddress, x.AddressProvenance,
                    WebsiteCash = x.Payments.Any(p => p.Provider == "WebsiteCash"),
                    StripePaid = x.Payments.Any(p => p.Provider == "StripeCheckout" && p.Status == PaymentStatus.Paid),
                    WebsiteStripe = x.Payments.Any(p => p.Provider == "StripeCheckout"),
                    FailedOnly = x.Payments.Any(p => p.Status == PaymentStatus.Failed) &&
                        !x.Payments.Any(p => p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Pending) })
                .ToListAsync(ct);
            foreach (var row in batch)
            {
                var source = row.WebsiteCash ? "Website cash" : row.WebsiteStripe ? "Website Stripe"
                    : row.AddressProvenance == AddressProvenance.WebsiteManual ? "Website order" : "POS telephone";
                var provenance = row.AddressProvenance;
                if (row.StripePaid && (provenance is null or AddressProvenance.Unknown) &&
                    verifiedCheckouts.TryGetValue(row.Id, out var snapshotAddress) &&
                    string.Equals(snapshotAddress, row.DeliveryAddress, StringComparison.Ordinal))
                    provenance = AddressProvenance.WebsiteManual;
                records.Add(new HistoricalStreetRecord(row.DeliveryAddress, provenance, source,
                    row.Status is not (OrderStatus.Draft or OrderStatus.Cancelled or OrderStatus.Refunded),
                    row.OrderType == OrderType.Delivery, !row.FailedOnly && (!row.WebsiteStripe || row.StripePaid)));
            }
            if (batch.Count < batchSize) break;
        }
        for (var offset = 0; ; offset += batchSize)
        {
            var batch = await db.CustomerAddresses.AsNoTracking().OrderBy(x => x.Id).Skip(offset).Take(batchSize)
                .Select(x => new { x.Postcode, x.Line1, x.Line2, x.AddressProvenance, x.IsArchived }).ToListAsync(ct);
            foreach (var row in batch)
                records.Add(new HistoricalStreetRecord(string.Join('\n', new[] { row.Postcode, row.Line1, row.Line2 }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    row.AddressProvenance, "Saved address", IsDelivery: !row.IsArchived));
            if (batch.Count < batchSize) break;
        }
        var existing = await db.PostcodeStreets.AsNoTracking().ToListAsync(ct);
        var audits = await db.PostcodeStreetAudits.AsNoTracking().Where(x => x.Action == "Edit")
            .Select(x => new PostcodeStreetAudit { Action = x.Action, PreviousValue = x.PreviousValue,
                NewValue = x.NewValue }).ToListAsync(ct);
        return Analyze(records, existing, audits);
    }

    public static async Task<RecoveryResult> ApplyAsync(AniseDbContext db, RecoveryRequest request, string staffId, CancellationToken ct)
    {
        var selections = request.Candidates ?? [];
        if (selections.Length is < 1 or > 500) throw new ArgumentException("Select between 1 and 500 candidates.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selection in selections)
        {
            var postcode = PostcodeDirectory.FormatPostcode(selection.Postcode);
            var street = PostcodeDirectory.NormalizeStreet(selection.StreetName);
            if (postcode is null || street is null || !keys.Add(AddressKeys.Postcode(postcode) + "|" + street.Value.Key))
                throw new ArgumentException("Selection contains an invalid or duplicate candidate.");
        }
        var preview = await PreviewAsync(db, ct); // Rebuild from current records; client labels are never trusted.
        var available = preview.Candidates.Where(x => x.Status == "New").ToDictionary(x => x.Key);
        int inserted = 0, skipped = 0, failed = 0;
        foreach (var key in keys)
        {
            if (!available.TryGetValue(key, out var candidate)) { skipped++; continue; }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var normalizedPostcode = AddressKeys.Postcode(candidate.Postcode);
                var streetKey = candidate.Key[(candidate.Key.IndexOf('|') + 1)..];
                var now = DateTimeOffset.UtcNow;
                var source = candidate.Sources.All(x => x == "POS telephone") ? "RecoveredTelephoneManual"
                    : candidate.Sources.All(x => x.StartsWith("Website", StringComparison.Ordinal)) ? "RecoveredWebsiteManual"
                    : candidate.Sources.All(x => x == "Saved address") ? "RecoveredSavedAddress" : "RecoveredMixed";
                var newId = Guid.NewGuid();
                // The range lock and unique key make simultaneous recovery requests idempotent.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    IF NOT EXISTS (SELECT 1 FROM dbo.PostcodeStreets WITH (UPDLOCK, HOLDLOCK)
                                   WHERE NormalizedPostcode = {normalizedPostcode} AND NormalizedStreetName = {streetKey})
                        INSERT INTO dbo.PostcodeStreets
                            (Id, Postcode, NormalizedPostcode, StreetName, NormalizedStreetName,
                             DataSource, ConfirmationCount, FirstConfirmedAtUtc, LastConfirmedAtUtc,
                             IsSuppressed, CreatedAtUtc)
                        VALUES ({newId}, {candidate.Postcode}, {normalizedPostcode}, {candidate.StreetName}, {streetKey},
                                {source}, 1, {now}, {now}, 0, {now});
                    """, ct);
                var insertedHere = await db.PostcodeStreets.AsNoTracking()
                    .Where(x => x.NormalizedPostcode == normalizedPostcode && x.NormalizedStreetName == streetKey)
                    .Select(x => x.Id).SingleAsync(ct) == newId;
                if (!insertedHere) { skipped++; await transaction.CommitAsync(ct); continue; }
                var auditValue = candidate.Postcode + " | " + candidate.StreetName + " | " +
                    string.Join("/", candidate.Sources.Select(x => x switch { "POS telephone" => "POS", "Website cash" => "Cash", "Website Stripe" => "Stripe", "Website order" => "Website", _ => "Saved" }));
                db.PostcodeStreetAudits.Add(new PostcodeStreetAudit { PostcodeStreetId = newId, Action = "Recover",
                    StaffId = staffId, NewValue = auditValue[..Math.Min(auditValue.Length, 160)] });
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                inserted++;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await transaction.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                failed++;
            }
        }
        return new RecoveryResult(inserted, skipped, failed);
    }
}
