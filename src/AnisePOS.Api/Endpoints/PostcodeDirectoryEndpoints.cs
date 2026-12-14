using System.Security.Claims;
using AnisePOS.Api.Data;
using AnisePOS.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace AnisePOS.Api.Endpoints;

public static class PostcodeDirectoryEndpoints
{
    public static void MapPostcodeDirectoryEndpoints(this IEndpointRouteBuilder app)
    {
        var directory = app.MapGroup("/api/postcode-streets").RequireAuthorization();
        directory.AddEndpointFilter(async (context, next) =>
        {
            if (!Guid.TryParse(context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffId))
                return Results.Forbid();
            var db = context.HttpContext.RequestServices.GetRequiredService<AniseDbContext>();
            var role = await db.StaffUsers.AsNoTracking().Where(x => x.Id == staffId && x.IsActive)
                .Select(x => (StaffRole?)x.Role).SingleOrDefaultAsync(context.HttpContext.RequestAborted);
            if (role is null || !context.HttpContext.User.IsInRole(role.Value.ToString())) return Results.Forbid();
            return await next(context);
        });
        directory.MapGet("/lookup", async (string? postcode, AniseDbContext db, IConfiguration config, PostcodeDirectoryMetrics metrics, CancellationToken ct) =>
        {
            var formatted = PostcodeDirectory.FormatPostcode(postcode);
            if (formatted is null) return Results.BadRequest(new { message = "Enter a complete UK postcode." });
            if (!config.GetValue("PostcodeDirectory:Enabled", true)) return Results.Ok(new { postcode = formatted, streets = Array.Empty<object>() });
            var key = AddressKeys.Postcode(formatted);
            var streets = await db.PostcodeStreets.AsNoTracking()
                .Where(x => x.NormalizedPostcode == key && !x.IsSuppressed)
                .OrderByDescending(x => x.ConfirmationCount).ThenByDescending(x => x.LastConfirmedAtUtc)
                .ThenBy(x => x.StreetName).Take(30)
                .Select(x => new { x.Id, x.StreetName }).ToListAsync(ct);
            metrics.Lookup(streets.Count > 0);
            return Results.Ok(new { postcode = formatted, streets });
        });
        directory.MapPost("/usage", (DirectoryUsage request, PostcodeDirectoryMetrics metrics) =>
        {
            if (request.Event == "localSelected") metrics.Selected();
            else if (request.Event == "googleFallback") metrics.GoogleFallback();
            else return Results.BadRequest();
            return Results.NoContent();
        });

        var management = directory.MapGroup("/manage").RequireAuthorization("ManageCustomers");
        management.MapGet("", async (string? query, AniseDbContext db, CancellationToken ct) =>
        {
            var term = query?.Trim() ?? "";
            if (term.Length > 120) return Results.BadRequest(new { message = "Search is too long." });
            var rows = db.PostcodeStreets.AsNoTracking();
            if (term.Length > 0)
            {
                var postcode = PostcodeDirectory.FormatPostcode(term);
                if (postcode is not null) { var key = AddressKeys.Postcode(postcode); rows = rows.Where(x => x.NormalizedPostcode == key); }
                else rows = rows.Where(x => x.StreetName.Contains(term));
            }
            var items = await rows.OrderBy(x => x.NormalizedPostcode).ThenBy(x => x.StreetName).Take(100)
                .Select(x => new { x.Id, x.Postcode, x.StreetName, x.DataSource, x.ConfirmationCount,
                    x.FirstConfirmedAtUtc, x.LastConfirmedAtUtc, x.IsSuppressed, x.UpdatedAtUtc }).ToListAsync(ct);
            return Results.Ok(items);
        });
        management.MapGet("/stats", async (AniseDbContext db, PostcodeDirectoryMetrics metrics, CancellationToken ct) => Results.Ok(new
        {
            activeCombinations = await db.PostcodeStreets.CountAsync(x => !x.IsSuppressed, ct),
            activePostcodes = await db.PostcodeStreets.Where(x => !x.IsSuppressed).Select(x => x.NormalizedPostcode).Distinct().CountAsync(ct),
            suppressed = await db.PostcodeStreets.CountAsync(x => x.IsSuppressed, ct),
            newLast30Days = await db.PostcodeStreets.CountAsync(x => x.CreatedAtUtc >= DateTimeOffset.UtcNow.AddDays(-30), ct),
            usage = metrics.Snapshot()
        }));
        management.MapGet("/recovery-preview", async (AniseDbContext db, CancellationToken ct) =>
            Results.Ok(await HistoricalStreetRecovery.PreviewAsync(db, ct)));
        management.MapPost("/recover", async (RecoveryRequest request, AniseDbContext db, ClaimsPrincipal staff, CancellationToken ct) =>
        {
            try
            {
                var result = await HistoricalStreetRecovery.ApplyAsync(db, request,
                    staff.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", ct);
                return Results.Ok(result);
            }
            catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
        });
        management.MapPost("", async (DirectoryEdit request, AniseDbContext db, ClaimsPrincipal staff, CancellationToken ct) =>
        {
            var postcode = PostcodeDirectory.FormatPostcode(request.Postcode);
            var street = PostcodeDirectory.NormalizeStreet(request.StreetName);
            if (postcode is null || street is null) return Results.BadRequest(new { message = "Enter a complete postcode and street name only." });
            var key = AddressKeys.Postcode(postcode);
            if (await db.PostcodeStreets.AnyAsync(x => x.NormalizedPostcode == key && x.NormalizedStreetName == street.Value.Key, ct))
                return Results.Conflict(new { message = "This postcode and street already exists." });
            var now = DateTimeOffset.UtcNow;
            var row = new PostcodeStreet { Postcode = postcode, NormalizedPostcode = key,
                StreetName = street.Value.Display, NormalizedStreetName = street.Value.Key,
                DataSource = "ManualVerified", FirstConfirmedAtUtc = now, LastConfirmedAtUtc = now };
            db.PostcodeStreets.Add(row);
            db.PostcodeStreetAudits.Add(new PostcodeStreetAudit { PostcodeStreetId = row.Id, Action = "Add",
                StaffId = staff.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", NewValue = postcode + " | " + street.Value.Display });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException e) when (IsDuplicate(e)) { return Results.Conflict(new { message = "This postcode and street already exists." }); }
            return Results.Created($"/api/postcode-streets/manage/{row.Id}", new { row.Id });
        });
        management.MapPatch("/{id:guid}", async (Guid id, DirectoryChange request, AniseDbContext db, ClaimsPrincipal staff, CancellationToken ct) =>
        {
            var row = await db.PostcodeStreets.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (row is null) return Results.NotFound();
            if (request.UpdatedAtUtc != row.UpdatedAtUtc) return Results.Conflict(new { message = "This entry changed. Refresh and try again." });
            var old = row.Postcode + " | " + row.StreetName + " | " + (row.IsSuppressed ? "suppressed" : "active");
            if (request.StreetName is not null)
            {
                var street = PostcodeDirectory.NormalizeStreet(request.StreetName);
                if (street is null) return Results.BadRequest(new { message = "Enter a street name only." });
                row.StreetName = street.Value.Display;
                row.NormalizedStreetName = street.Value.Key;
            }
            if (request.IsSuppressed.HasValue) row.IsSuppressed = request.IsSuppressed.Value;
            if (old == row.Postcode + " | " + row.StreetName + " | " + (row.IsSuppressed ? "suppressed" : "active")) return Results.NoContent();
            // SQL stores whole seconds; keep this token monotonic for rapid edits.
            var now = DateTimeOffset.UtcNow;
            row.UpdatedAtUtc = row.UpdatedAtUtc is { } previous && now.ToUnixTimeSeconds() <= previous.ToUnixTimeSeconds()
                ? DateTimeOffset.FromUnixTimeSeconds(previous.ToUnixTimeSeconds() + 1) : now;
            db.PostcodeStreetAudits.Add(new PostcodeStreetAudit { PostcodeStreetId = id, Action = "Edit",
                StaffId = staff.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", PreviousValue = old,
                NewValue = row.Postcode + " | " + row.StreetName + " | " + (row.IsSuppressed ? "suppressed" : "active") });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "This entry changed. Refresh and try again." }); }
            catch (DbUpdateException e) when (IsDuplicate(e)) { return Results.Conflict(new { message = "This postcode and street already exists." }); }
            return Results.NoContent();
        });
    }

    public sealed record DirectoryEdit(string? Postcode, string? StreetName);
    public sealed record DirectoryChange(string? StreetName, bool? IsSuppressed, DateTimeOffset? UpdatedAtUtc);
    public sealed record DirectoryUsage(string Event);
    private static bool IsDuplicate(DbUpdateException error) => error.InnerException is Microsoft.Data.SqlClient.SqlException sql && sql.Number is 2601 or 2627;
}
