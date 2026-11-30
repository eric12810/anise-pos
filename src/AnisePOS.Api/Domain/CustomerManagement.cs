using AnisePOS.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AnisePOS.Api.Domain;

public enum CustomerMatch { InvalidPhone, Matched, Created, Ambiguous }
public sealed record CustomerAssociation(CustomerMatch Match, Customer? Customer, CustomerAddress? Address);

// Call inside the caller's transaction. The SQL application lock serializes POS orders and
// manual saves for one canonical phone without making telephone globally unique.
public sealed class CustomerManagement(AniseDbContext db)
{
    public async Task<CustomerAssociation> AssociateAsync(string? phone, string? name, string? deliveryAddress,
        bool isDelivery, bool isOrder, Guid? selectedCustomerId = null, CancellationToken ct = default,
        bool websiteGuest = false, string? email = null)
    {
        var normalized = TelephoneNumbers.Normalize(phone);
        if (normalized is null) return new(CustomerMatch.InvalidPhone, null, null);
        await db.Database.ExecuteSqlInterpolatedAsync($"DECLARE @result int; EXEC @result = sp_getapplock @Resource={"C" + normalized}, @LockMode={"Exclusive"}, @LockOwner={"Transaction"}, @LockTimeout={10000}; IF @result < 0 THROW 51000, 'Customer lock unavailable', 1", ct);
        var suffix = normalized[^7..];
        var candidates = await db.Customers.Include(c => c.Addresses)
            .Where(c => !c.IsArchived && (c.NormalizedPhone == normalized ||
                (c.NormalizedPhone == null && c.Phone != null && c.Phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(suffix))))
            .ToListAsync(ct);
        var matches = candidates.Where(c => TelephoneNumbers.Normalize(c.Phone) == normalized || c.NormalizedPhone == normalized).ToList();
        if (websiteGuest)
        {
            // A public phone number is a search hint, never proof of identity. Do not
            // create another profile when the phone already belongs to an uncertain person.
            var submittedName = AddressKeys.Part(name);
            var submittedEmail = email?.Trim();
            if (submittedName.Length == 0) return new(CustomerMatch.Ambiguous, null, null);
            if (matches.Count > 0)
            {
                var eligible = matches.Where(c =>
                    AddressKeys.Part(string.Join(" ", new[] { c.FirstName, c.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))) == submittedName &&
                    (string.IsNullOrWhiteSpace(c.Email) || string.IsNullOrWhiteSpace(submittedEmail) ||
                     string.Equals(c.Email.Trim(), submittedEmail, StringComparison.OrdinalIgnoreCase)) &&
                    ((!string.IsNullOrWhiteSpace(c.Email) && !string.IsNullOrWhiteSpace(submittedEmail) &&
                      string.Equals(c.Email.Trim(), submittedEmail, StringComparison.OrdinalIgnoreCase)) ||
                     (isDelivery && TryParseAddress(deliveryAddress, out var submitted) &&
                      c.Addresses.Any(a => !a.IsArchived && AddressKeys.Create(a.Line1, a.Line2, a.City, a.Postcode) ==
                          AddressKeys.Create(submitted.Line1, submitted.Line2, "", submitted.Postcode))))).ToList();
                if (eligible.Count != 1) return new(CustomerMatch.Ambiguous, null, null);
                selectedCustomerId = eligible[0].Id;
            }
            else if (!string.IsNullOrWhiteSpace(submittedEmail) &&
                await db.Customers.AnyAsync(c => c.Email != null && c.Email == submittedEmail, ct))
                return new(CustomerMatch.Ambiguous, null, null);
        }
        if (selectedCustomerId.HasValue && matches.All(c => c.Id != selectedCustomerId.Value))
            return new(CustomerMatch.InvalidPhone, null, null);
        if (matches.Count > 1 && !selectedCustomerId.HasValue) return new(CustomerMatch.Ambiguous, null, null);
        var now = DateTimeOffset.UtcNow;
        var customer = selectedCustomerId.HasValue ? matches.Single(c => c.Id == selectedCustomerId.Value) : matches.SingleOrDefault();
        var match = customer is null ? CustomerMatch.Created : CustomerMatch.Matched;
        if (customer is null)
        {
            customer = new Customer { Phone = phone?.Trim(), NormalizedPhone = normalized };
            if (!string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            {
                var trimmed = name.Trim();
                var split = trimmed.LastIndexOf(' ', Math.Min(80, trimmed.Length - 1));
                var first = split < 0 ? trimmed : trimmed[..split].Trim();
                var last = split < 0 ? null : trimmed[(split + 1)..].Trim();
                if (first.Length is >= 1 and <= 80 && (last?.Length ?? 0) <= 80)
                { customer.FirstName = first; customer.LastName = last; }
            }
            db.Customers.Add(customer);
            if (websiteGuest && !string.IsNullOrWhiteSpace(email)) customer.Email = email.Trim();
        }
        if (isOrder) customer.LastOrderAtUtc = now;
        CustomerAddress? address = null;
        if (isDelivery && TryParseAddress(deliveryAddress, out var parsed))
        {
            var key = AddressKeys.Create(parsed.Line1, parsed.Line2, "", parsed.Postcode);
            address = customer.Addresses.FirstOrDefault(a => !a.IsArchived &&
                (a.AddressKey == key || AddressKeys.Create(a.Line1, a.Line2, a.City, a.Postcode) == key));
            if (address is null)
            {
                address = new CustomerAddress { Customer = customer, Line1 = parsed.Line1, Line2 = parsed.Line2,
                    Postcode = parsed.Postcode, Label = "Address" };
                db.CustomerAddresses.Add(address);
            }
            if (isOrder) address.LastUsedAtUtc = now;
            // Clear the old default before the new address is inserted or updated.
            // The filtered unique index checks each SQL statement independently.
            if (!address.IsDefault && ((isOrder && !customer.Addresses.Any(a => !a.IsArchived && a.IsDefault && a.LastUsedAtUtc > now)) || !customer.Addresses.Any(a => !a.IsArchived && a.IsDefault)))
            {
                var oldDefaults = customer.Addresses.Where(a => a != address && !a.IsArchived && a.IsDefault).ToList();
                if (oldDefaults.Count > 0)
                {
                    var cleared = await db.CustomerAddresses.Where(a => a.CustomerId == customer.Id && !a.IsArchived && a.IsDefault)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.IsDefault, false), ct);
                    if (cleared != oldDefaults.Count) throw new DbUpdateConcurrencyException("The previous default address changed during this order.");
                    foreach (var saved in oldDefaults)
                    {
                        var property = db.Entry(saved).Property(a => a.IsDefault);
                        property.OriginalValue = false;
                        property.CurrentValue = false;
                        property.IsModified = false;
                    }
                }
                address.IsDefault = true;
            }
        }
        return new(match, customer, address);
    }

    public static bool TryParseAddress(string? value, out (string Postcode, string Line1, string? Line2) address)
    {
        address = default;
        var lines = value?.Split('\n', StringSplitOptions.TrimEntries) ?? [];
        if (lines.Length is < 2 or > 3 || lines.Any(string.IsNullOrWhiteSpace)) return false;
        var postcode = AddressKeys.Postcode(lines[0]);
        if (!System.Text.RegularExpressions.Regex.IsMatch(postcode, @"^(GIR0AA|[A-Z]{1,2}[0-9][A-Z0-9]?[0-9][A-Z]{2})$")) return false;
        if (lines[1].Length > 150 || (lines.Length == 3 && lines[2].Length > 150) || lines.Any(x => x.Any(char.IsControl))) return false;
        address = (postcode[..^3] + " " + postcode[^3..], lines[1], lines.Length == 3 ? lines[2] : null);
        return true;
    }
}
