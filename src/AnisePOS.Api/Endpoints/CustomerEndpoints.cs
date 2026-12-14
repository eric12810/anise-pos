using System.Security.Claims;
using System.ComponentModel.DataAnnotations;
using AnisePOS.Api.Data;
using AnisePOS.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace AnisePOS.Api.Endpoints;

public static class CustomerEndpoints
{
    // A placed order is a sale even while its cash payment is pending. Cancelled,
    // draft orders are excluded. A completed full refund does
    // not remove an otherwise qualifying order from order frequency.
    private static IQueryable<Order> Qualifying(AniseDbContext db) => db.Orders.AsNoTracking()
        .Where(o => o.CustomerId != null && o.Status != OrderStatus.Draft &&
            o.Status != OrderStatus.Cancelled &&
            (o.Payments.Any(p => p.Method == PaymentMethod.Cash && p.Status != PaymentStatus.Failed && p.Status != PaymentStatus.Voided) ||
             o.Payments.Any(p => p.PaidAtUtc != null && (p.Status == PaymentStatus.Paid ||
                 p.Status == PaymentStatus.PartiallyRefunded || p.Status == PaymentStatus.Refunded || p.Status == PaymentStatus.RefundPending))));

    public static void MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/customers").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            if (!Guid.TryParse(context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffId))
                return Results.Forbid();
            var db = context.HttpContext.RequestServices.GetRequiredService<AniseDbContext>();
            var current = await db.StaffUsers.AsNoTracking().Where(s => s.Id == staffId && s.IsActive)
                .Select(s => (StaffRole?)s.Role).SingleOrDefaultAsync(context.HttpContext.RequestAborted);
            if (current is null || !context.HttpContext.User.IsInRole(current.Value.ToString())) return Results.Forbid();
            context.HttpContext.Items["CustomerManager"] = current is StaffRole.Owner or StaffRole.Manager;
            return await next(context);
        });
        group.MapGet("", async (string? query, string? filter, string? sort, int page, int pageSize, HttpContext context, AniseDbContext db, CancellationToken ct) =>
        {
            var manager = context.Items["CustomerManager"] is true;
            if (!manager && sort == "spending") return Results.Forbid();
            page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 50);
            var now = DateTimeOffset.UtcNow;
            var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("Europe/London"));
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
            var monthStart = new DateTimeOffset(new DateTime(local.Year, local.Month, 1), zone.GetUtcOffset(new DateTime(local.Year, local.Month, 1))).ToUniversalTime();
            var inactiveSince = BusinessDayStart(now, 90);
            var orders = Qualifying(db);
            var customers = db.Customers.AsNoTracking().Select(c => new
            {
                c.Id, c.FirstName, c.LastName, c.Phone, c.NormalizedPhone, c.Email, c.CreatedAtUtc, c.IsArchived,
                OrderCount = orders.Count(o => o.CustomerId == c.Id),
                FirstOrderAtUtc = orders.Where(o => o.CustomerId == c.Id).Min(o => (DateTimeOffset?)o.CreatedAtUtc),
                LastOrderAtUtc = orders.Where(o => o.CustomerId == c.Id).Max(o => (DateTimeOffset?)o.CreatedAtUtc),
                Gross = orders.Where(o => o.CustomerId == c.Id).Sum(o => (decimal?)o.Total) ?? 0,
                Refunds = db.Refunds.Where(r => r.Status == RefundStatus.Completed &&
                    orders.Any(o => o.Id == r.OrderId && o.CustomerId == c.Id))
                    .Sum(r => (decimal?)r.Amount) ?? 0,
                AddressCount = c.Addresses.Count(a => !a.IsArchived)
            });
            if (filter == "archived") customers = customers.Where(c => c.IsArchived);
            else
            {
                customers = customers.Where(c => !c.IsArchived);
                customers = filter switch
                {
                    "new" => customers.Where(c => c.FirstOrderAtUtc >= monthStart),
                    "returning" => customers.Where(c => c.OrderCount >= 2),
                    "inactive" => customers.Where(c => c.LastOrderAtUtc == null || c.LastOrderAtUtc < inactiveSince),
                    _ => customers
                };
            }
            if (!string.IsNullOrWhiteSpace(query))
            {
                var term = query.Trim();
                if (term.Length > 100) return Results.BadRequest(new { message = "Search is limited to 100 characters." });
                var phone = TelephoneNumbers.Normalize(term);
                customers = customers.Where(c =>
                    ((c.FirstName ?? "") + " " + (c.LastName ?? "")).Contains(term) ||
                    (c.Phone != null && c.Phone.Contains(term)) ||
                    (c.NormalizedPhone != null && c.NormalizedPhone.Contains(phone ?? term)) ||
                    (c.Email != null && c.Email.Contains(term)) ||
                    db.CustomerAddresses.Any(a => a.CustomerId == c.Id && !a.IsArchived &&
                        ((a.Postcode != null && a.Postcode.Contains(term)) || a.Line1.Contains(term) ||
                         (a.Line2 != null && a.Line2.Contains(term)) || a.City.Contains(term))));
            }
            customers = sort switch
            {
                "created" => customers.OrderByDescending(c => c.CreatedAtUtc),
                "spending" => customers.OrderByDescending(c => c.Gross - c.Refunds),
                "orders" => customers.OrderByDescending(c => c.OrderCount),
                "name" => customers.OrderBy(c => c.FirstName).ThenBy(c => c.LastName),
                _ => customers.OrderByDescending(c => c.LastOrderAtUtc).ThenByDescending(c => c.CreatedAtUtc)
            };
            var count = await customers.CountAsync(ct);
            var rows = await customers.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
            return Results.Ok(new { page, pageSize, totalCount = count, items = rows.Select(c => new
            { c.Id, name = string.Join(" ", new[] { c.FirstName, c.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))),
                c.Phone, c.Email, c.IsArchived, c.CreatedAtUtc, c.OrderCount, c.FirstOrderAtUtc,
                c.LastOrderAtUtc, c.AddressCount, netSpending = manager ? (decimal?)(c.Gross - c.Refunds) : null }) });
        });

        group.MapGet("/statistics", async (AniseDbContext db, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("Europe/London"));
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
            var month = new DateTimeOffset(new DateTime(local.Year, local.Month, 1), zone.GetUtcOffset(new DateTime(local.Year, local.Month, 1))).ToUniversalTime();
            var recentSince = BusinessDayStart(now, 30);
            var orders = Qualifying(db);
            var active = db.Customers.AsNoTracking().Where(c => !c.IsArchived);
            return Results.Ok(new {
                totalActive = await active.CountAsync(ct),
                newThisMonth = await active.CountAsync(c => orders.Any(o => o.CustomerId == c.Id) &&
                    !orders.Any(o => o.CustomerId == c.Id && o.CreatedAtUtc < month), ct),
                returning = await active.CountAsync(c => orders.Count(o => o.CustomerId == c.Id) >= 2, ct),
                orderedLast30Days = await active.CountAsync(c => orders.Any(o => o.CustomerId == c.Id && o.CreatedAtUtc >= recentSince), ct)
            });
        });

        group.MapGet("/phone-conflicts", async (string phone, Guid? exceptId, AniseDbContext db, CancellationToken ct) =>
        {
            var normalized = TelephoneNumbers.Normalize(phone);
            if (normalized is null) return Results.BadRequest(new { message = "Enter a valid telephone number." });
            var suffix = normalized[^7..];
            var candidates = await db.Customers.AsNoTracking().Where(c => !c.IsArchived && c.Id != exceptId &&
                (c.NormalizedPhone == normalized || (c.NormalizedPhone == null && c.Phone != null &&
                    c.Phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(suffix))))
                .Select(c => new { c.Id, c.FirstName, c.LastName, c.Phone, c.NormalizedPhone }).Take(50).ToListAsync(ct);
            var matches = candidates.Where(c => TelephoneNumbers.Normalize(c.Phone) == normalized || c.NormalizedPhone == normalized)
                .Select(c => new { c.Id, c.FirstName, c.LastName }).ToList();
            return Results.Ok(new { count = matches.Count, items = matches });
        });

        group.MapGet("/{id:guid}", async (Guid id, HttpContext context, AniseDbContext db, CancellationToken ct) =>
        {
            var c = await db.Customers.AsNoTracking().Where(c => c.Id == id).Select(c => new
            { c.Id, c.FirstName, c.LastName, c.Phone, c.Email, c.CreatedAtUtc, c.UpdatedAtUtc, c.IsArchived }).SingleOrDefaultAsync(ct);
            if (c is null) return Results.NotFound();
            var orders = Qualifying(db).Where(o => o.CustomerId == id);
            var count = await orders.CountAsync(ct);
            var gross = await orders.SumAsync(o => (decimal?)o.Total, ct) ?? 0;
            var refunds = await db.Refunds.AsNoTracking().Where(r => r.Status == RefundStatus.Completed &&
                orders.Any(o => o.Id == r.OrderId))
                .SumAsync(r => (decimal?)r.Amount, ct) ?? 0;
            var addresses = await db.CustomerAddresses.AsNoTracking().Where(a => a.CustomerId == id)
                .OrderBy(a => a.IsArchived).ThenByDescending(a => a.LastUsedAtUtc).Select(a => new
                { a.Id, a.Label, a.Line1, a.Line2, a.City, a.Postcode, a.DeliveryInstructions, a.IsDefault, a.IsArchived, a.LastUsedAtUtc, a.UpdatedAtUtc }).ToListAsync(ct);
            var first = await orders.MinAsync(o => (DateTimeOffset?)o.CreatedAtUtc, ct);
            var last = await orders.MaxAsync(o => (DateTimeOffset?)o.CreatedAtUtc, ct);
            var websiteCount = await orders.CountAsync(o => o.Payments.Any(p => p.Provider == "WebsiteCash" || p.Provider == "StripeCheckout"), ct);
            var favouriteDishes = await orders.Where(o => o.Total > (o.Refunds.Where(r => r.Status == RefundStatus.Completed).Sum(r => (decimal?)r.Amount) ?? 0))
                .SelectMany(o => o.Lines).GroupBy(l => l.ProductName).Select(g => new { name = g.Key, quantity = g.Sum(l => l.Quantity) })
                .OrderByDescending(x => x.quantity).Take(5).ToListAsync(ct);
            var manager = context.Items["CustomerManager"] is true;
            return Results.Ok(new { customer = c, metrics = new { orderCount = count, grossSales = manager ? (decimal?)gross : null,
                completedRefunds = manager ? (decimal?)refunds : null, netSpending = manager ? (decimal?)(gross - refunds) : null,
                averageNetOrderValue = manager ? (decimal?)(count == 0 ? 0 : (gross - refunds) / count) : null,
                firstOrderAtUtc = first, lastOrderAtUtc = last,
                averageDaysBetweenOrders = count < 2 || first is null || last is null ? (double?)null : (last.Value - first.Value).TotalDays / (count - 1),
                collectionCount = await orders.CountAsync(o => o.OrderType == OrderType.Collection, ct),
                deliveryCount = await orders.CountAsync(o => o.OrderType == OrderType.Delivery, ct),
                websiteCount, posCount = count - websiteCount, favouriteDishes = manager ? favouriteDishes : favouriteDishes.Take(0).ToList() }, addresses });
        });

        group.MapGet("/{id:guid}/orders", async (Guid id, int page, int pageSize, DateOnly? startDate,
            DateOnly? endDate, OrderType? orderType, OrderStatus? status, string? channel, AniseDbContext db, CancellationToken ct) =>
        {
            page = Math.Max(page, 1); pageSize = Math.Clamp(pageSize, 1, 50);
            if (startDate.HasValue && endDate.HasValue && endDate < startDate) return Results.BadRequest(new { message = "Choose a valid date range." });
            if (!await db.Customers.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
            var source = db.Orders.AsNoTracking().Where(o => o.CustomerId == id);
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
            if (startDate.HasValue)
            {
                var from = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(startDate.Value.ToDateTime(TimeOnly.MinValue), zone));
                source = source.Where(o => o.CreatedAtUtc >= from);
            }
            if (endDate.HasValue)
            {
                var to = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(endDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), zone));
                source = source.Where(o => o.CreatedAtUtc < to);
            }
            if (orderType.HasValue) source = source.Where(o => o.OrderType == orderType.Value);
            if (status.HasValue) source = source.Where(o => o.Status == status.Value);
            if (channel == "website") source = source.Where(o => o.Payments.Any(p => p.Provider == "WebsiteCash" || p.Provider == "StripeCheckout"));
            if (channel == "pos") source = source.Where(o => !o.Payments.Any(p => p.Provider == "WebsiteCash" || p.Provider == "StripeCheckout"));
            var count = await source.CountAsync(ct);
            var rows = await source.OrderByDescending(o => o.CreatedAtUtc).Skip((page - 1) * pageSize).Take(pageSize)
                .Select(o => new { o.OrderNumber, o.CreatedAtUtc, o.OrderType, o.Status, o.CustomerName, o.CustomerPhone,
                    o.DeliveryAddress, o.Total, paymentMethod = o.Payments.OrderByDescending(p => p.CreatedAtUtc).Select(p => (PaymentMethod?)p.Method).FirstOrDefault(),
                    refundAmount = o.Refunds.Where(r => r.Status == RefundStatus.Completed).Sum(r => (decimal?)r.Amount) ?? 0,
                    website = o.Payments.Any(p => p.Provider == "WebsiteCash" || p.Provider == "StripeCheckout") }).ToListAsync(ct);
            return Results.Ok(new { page, pageSize, totalCount = count, items = rows.Select(o => new { o.OrderNumber, o.CreatedAtUtc,
                o.OrderType, o.Status, o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.Total, o.paymentMethod,
                o.refundAmount, netValue = o.Total - o.refundAmount, channel = o.website ? "Website" : "POS (telephone/walk-in unknown)" }) });
        });

        group.MapPost("", async (CustomerEdit input, AniseDbContext db, ClaimsPrincipal staff,
            ILogger<CustomerManagement> logger, CancellationToken ct) =>
        {
            var error = Validate(input);
            if (error is not null) return Results.BadRequest(new { message = error });
            if (input.Email is not null && await db.Customers.AnyAsync(c => c.Email == input.Email.Trim(), ct))
                return Results.Conflict(new { message = "Another customer already uses this email." });
            var c = new Customer { UpdatedAtUtc = DateTimeOffset.UtcNow }; Apply(c, input); db.Customers.Add(c);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "Customer details conflict with an existing profile." }); }
            logger.LogInformation("Customer {CustomerId} created by staff {StaffId}", c.Id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Created($"/api/customers/{c.Id}", new { c.Id, c.UpdatedAtUtc });
        });

        group.MapPut("/{id:guid}", async (Guid id, CustomerEdit input, AniseDbContext db, ClaimsPrincipal staff,
            ILogger<CustomerManagement> logger, CancellationToken ct) =>
        {
            var error = Validate(input);
            if (error is not null) return Results.BadRequest(new { message = error });
            var c = await db.Customers.FindAsync([id], ct);
            if (c is null) return Results.NotFound();
            if (c.UpdatedAtUtc != input.UpdatedAtUtc) return Results.Conflict(new { message = "This profile changed. Reload it before saving." });
            if (input.Email is not null && await db.Customers.AnyAsync(x => x.Id != id && x.Email == input.Email.Trim(), ct))
                return Results.Conflict(new { message = "Another customer already uses this email." });
            Apply(c, input); c.UpdatedAtUtc = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "This profile changed. Reload it before saving." }); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "Customer details conflict with another profile." }); }
            logger.LogInformation("Customer {CustomerId} contact details edited by staff {StaffId}", id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Ok(new { c.Id, c.UpdatedAtUtc });
        });

        group.MapPut("/{id:guid}/archive", async (Guid id, bool archived, DateTimeOffset? updatedAtUtc,
            AniseDbContext db, ClaimsPrincipal staff, ILogger<CustomerManagement> logger, CancellationToken ct) =>
        {
            var c = await db.Customers.FindAsync([id], ct);
            if (c is null) return Results.NotFound();
            if (c.UpdatedAtUtc != updatedAtUtc) return Results.Conflict(new { message = "This profile changed. Reload it before changing its archive state." });
            c.IsArchived = archived; c.UpdatedAtUtc = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "This profile changed. Reload it before changing its archive state." }); }
            logger.LogInformation("Customer {CustomerId} archive state changed to {Archived} by staff {StaffId}", id, archived, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Ok(new { c.Id, c.IsArchived, c.UpdatedAtUtc });
        }).RequireAuthorization("ManageCustomers");

        group.MapPost("/{id:guid}/addresses", async (Guid id, AddressEdit input, AniseDbContext db, ClaimsPrincipal staff,
            ILogger<CustomerManagement> logger, IServiceScopeFactory scopes, IConfiguration config, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var error = Validate(input);
            if (error is not null) return Results.BadRequest(new { message = error });
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && !c.IsArchived, ct);
            if (customer is null) return Results.NotFound();
            if (await DuplicateAddress(db, id, null, input.Line1, input.Line2, input.Postcode, ct))
                return Results.Conflict(new { message = "This customer already has that address." });
            var address = new CustomerAddress { CustomerId = id, UpdatedAtUtc = DateTimeOffset.UtcNow };
            Apply(address, input);
            address.AddressProvenance = input.IndependentlyEntered ? AddressProvenance.TelephoneManual : AddressProvenance.Unknown;
            db.CustomerAddresses.Add(address);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "This address conflicts with an existing saved address." }); }
            var learning = await PostcodeDirectory.LearnAfterSaveAsync(scopes, AddressText(address), address.AddressProvenance,
                config, loggerFactory.CreateLogger("PostcodeDirectory"), ct);
            logger.LogInformation("Address {AddressId} created for customer {CustomerId} by staff {StaffId}", address.Id, id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Created($"/api/customers/{id}/addresses/{address.Id}", new { address.Id, address.UpdatedAtUtc,
                streetLearned = learning is DirectoryLearningResult.Inserted or DirectoryLearningResult.Existing });
        });

        group.MapPut("/{id:guid}/addresses/{addressId:guid}", async (Guid id, Guid addressId, AddressEdit input,
            AniseDbContext db, ClaimsPrincipal staff, ILogger<CustomerManagement> logger,
            IServiceScopeFactory scopes, IConfiguration config, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var error = Validate(input);
            if (error is not null) return Results.BadRequest(new { message = error });
            var address = await db.CustomerAddresses.SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == id && !a.Customer.IsArchived, ct);
            if (address is null) return Results.NotFound();
            if (address.UpdatedAtUtc != input.UpdatedAtUtc) return Results.Conflict(new { message = "This address changed. Reload it before saving." });
            if (await DuplicateAddress(db, id, addressId, input.Line1, input.Line2, input.Postcode, ct))
                return Results.Conflict(new { message = "This customer already has that address." });
            var addressChanged = AddressKeys.Create(address.Line1, address.Line2, "", address.Postcode) !=
                AddressKeys.Create(input.Line1, input.Line2, "", input.Postcode);
            address.AddressProvenance = AddressProvenance.ForCustomerEdit(address.AddressProvenance,
                addressChanged, input.IndependentlyEntered);
            Apply(address, input); address.UpdatedAtUtc = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "This address changed. Reload it before saving." }); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "This address conflicts with an existing saved address." }); }
            var learning = addressChanged && input.IndependentlyEntered
                ? await PostcodeDirectory.LearnAfterSaveAsync(scopes, AddressText(address), address.AddressProvenance,
                    config, loggerFactory.CreateLogger("PostcodeDirectory"), ct)
                : DirectoryLearningResult.Rejected;
            logger.LogInformation("Address {AddressId} edited for customer {CustomerId} by staff {StaffId}", addressId, id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Ok(new { address.Id, address.UpdatedAtUtc,
                streetLearned = learning is DirectoryLearningResult.Inserted or DirectoryLearningResult.Existing });
        });

        group.MapPut("/{id:guid}/addresses/{addressId:guid}/archive", async (Guid id, Guid addressId, bool archived, DateTimeOffset? updatedAtUtc,
            AniseDbContext db, ClaimsPrincipal staff, ILogger<CustomerManagement> logger, CancellationToken ct) =>
        {
            var address = await db.CustomerAddresses.SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == id && !a.Customer.IsArchived, ct);
            if (address is null) return Results.NotFound();
            if (address.UpdatedAtUtc != updatedAtUtc) return Results.Conflict(new { message = "This address changed. Reload it before changing its archive state." });
            if (!archived && await DuplicateAddress(db, id, addressId, address.Line1, address.Line2, address.Postcode, ct))
                return Results.Conflict(new { message = "Another active address has the same details. Edit the archived address before restoring it." });
            address.IsArchived = archived;
            if (archived) address.IsDefault = false;
            address.UpdatedAtUtc = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "This address changed. Reload it before changing its archive state." }); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "This address cannot be restored because it conflicts with an active address." }); }
            logger.LogInformation("Address {AddressId} archive state changed to {Archived} for customer {CustomerId} by staff {StaffId}", addressId, archived, id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Ok(new { address.Id, address.IsArchived, address.UpdatedAtUtc });
        });

        group.MapPut("/{id:guid}/addresses/{addressId:guid}/default", async (Guid id, Guid addressId, DateTimeOffset? updatedAtUtc,
            AniseDbContext db, ClaimsPrincipal staff, ILogger<CustomerManagement> logger, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var address = await db.CustomerAddresses.SingleOrDefaultAsync(a => a.Id == addressId && a.CustomerId == id && !a.IsArchived && !a.Customer.IsArchived, ct);
            if (address is null) return Results.NotFound();
            if (address.UpdatedAtUtc != updatedAtUtc) return Results.Conflict(new { message = "This address changed. Reload it before changing its default state." });
            await db.CustomerAddresses.Where(a => a.CustomerId == id && a.Id != addressId && a.IsDefault && !a.IsArchived)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false), ct);
            address.IsDefault = true; address.UpdatedAtUtc = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "The preferred address changed. Reload and try again." }); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "The preferred address changed. Reload and try again." }); }
            logger.LogInformation("Default address set to {AddressId} for customer {CustomerId} by staff {StaffId}", addressId, id, staff.FindFirstValue(ClaimTypes.NameIdentifier));
            return Results.Ok(new { address.Id, address.IsDefault, address.UpdatedAtUtc });
        });

        group.MapGet("/{id:guid}/duplicates", async (Guid id, AniseDbContext db, CancellationToken ct) =>
        {
            var c = await db.Customers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return Results.NotFound();
            var orders = Qualifying(db);
            var candidates = await db.Customers.AsNoTracking().Where(x => x.Id != id &&
                ((c.NormalizedPhone != null && x.NormalizedPhone == c.NormalizedPhone) ||
                 (c.Email != null && x.Email == c.Email)))
                .Take(25).Select(x => new { x.Id, x.FirstName, x.LastName, x.Phone, x.Email, x.IsArchived,
                    orderCount = orders.Count(o => o.CustomerId == x.Id), addresses = x.Addresses.Select(a => new { a.Line1, a.Line2, a.City, a.Postcode, a.IsArchived }).ToList() }).ToListAsync(ct);
            return Results.Ok(candidates);
        }).RequireAuthorization("ManageCustomers");
    }

    private static string? Validate(CustomerEdit input)
    {
        if (string.IsNullOrWhiteSpace(input.FirstName) || input.FirstName.Trim().Length > 80 || input.LastName?.Trim().Length > 80)
            return "Enter a first name of up to 80 characters and a last name of up to 80 characters.";
        if (TelephoneNumbers.Normalize(input.Phone) is null) return "Enter a valid telephone number.";
        if (input.Phone?.Length > 30) return "Telephone number is too long.";
        if (!string.IsNullOrWhiteSpace(input.Email) && (input.Email.Length > 254 || !new EmailAddressAttribute().IsValid(input.Email)))
            return "Enter a valid email address.";
        return null;
    }
    private static void Apply(Customer c, CustomerEdit input)
    {
        c.FirstName = input.FirstName.Trim(); c.LastName = input.LastName?.Trim();
        c.Phone = input.Phone.Trim(); c.NormalizedPhone = TelephoneNumbers.Normalize(input.Phone);
        c.Email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim().ToLowerInvariant();
    }
    private static string? Validate(AddressEdit input)
    {
        if (string.IsNullOrWhiteSpace(input.Line1) || input.Line1.Length > 150 || input.Line2?.Length > 150 ||
            string.IsNullOrWhiteSpace(input.City) || input.City.Length > 100 || string.IsNullOrWhiteSpace(input.Postcode) || input.Postcode.Length > 20 ||
            string.IsNullOrWhiteSpace(input.Label) || input.Label.Length > 50 || input.DeliveryInstructions?.Length > 500)
            return "Check the address fields and their lengths.";
        var postcode = AddressKeys.Postcode(input.Postcode);
        if (!System.Text.RegularExpressions.Regex.IsMatch(postcode, @"^(GIR0AA|[A-Z]{1,2}[0-9][A-Z0-9]?[0-9][A-Z]{2})$"))
            return "Enter a valid UK postcode.";
        if (new[] { input.Line1, input.Line2, input.City, input.Label, input.DeliveryInstructions }.Any(x => x?.Any(char.IsControl) == true))
            return "Address fields cannot contain control characters.";
        return null;
    }
    private static void Apply(CustomerAddress address, AddressEdit input)
    {
        address.Label = input.Label.Trim(); address.Line1 = input.Line1.Trim();
        address.Line2 = string.IsNullOrWhiteSpace(input.Line2) ? null : input.Line2.Trim();
        address.City = input.City.Trim();
        var postcode = AddressKeys.Postcode(input.Postcode);
        address.Postcode = postcode[..^3] + " " + postcode[^3..];
        address.DeliveryInstructions = string.IsNullOrWhiteSpace(input.DeliveryInstructions) ? null : input.DeliveryInstructions.Trim();
    }
    private static string AddressText(CustomerAddress address) => string.Join('\n',
        new[] { address.Postcode, address.Line1, address.Line2 }.Where(x => !string.IsNullOrWhiteSpace(x)));
    private static async Task<bool> DuplicateAddress(AniseDbContext db, Guid customerId, Guid? exceptId,
        string? line1, string? line2, string? postcode, CancellationToken ct)
    {
        var source = db.CustomerAddresses.AsNoTracking().Where(a => a.CustomerId == customerId && !a.IsArchived);
        if (exceptId.HasValue) source = source.Where(a => a.Id != exceptId.Value);
        var candidates = await source.Select(a => new { a.Line1, a.Line2, a.Postcode }).ToListAsync(ct);
        var key = AddressKeys.Create(line1, line2, "", postcode);
        return candidates.Any(a => AddressKeys.Create(a.Line1, a.Line2, "", a.Postcode) == key);
    }
    private static DateTimeOffset BusinessDayStart(DateTimeOffset now, int daysBack)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).AddDays(-daysBack);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone));
    }
}

public sealed record CustomerEdit(string FirstName, string? LastName, string Phone, string? Email, DateTimeOffset? UpdatedAtUtc);
public sealed record AddressEdit(string Label, string Line1, string? Line2, string City, string Postcode,
    string? DeliveryInstructions, DateTimeOffset? UpdatedAtUtc, bool IndependentlyEntered = false);
