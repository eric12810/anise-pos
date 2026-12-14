using AnisePOS.Api.Domain;
using AnisePOS.Api.Data;
using AnisePOS.Api.Endpoints;
using AnisePOS.Api.Notifications;
using AnisePOS.Api;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using System.Security.Cryptography;
using System.Text.Json;
using WebPush;

for (var i = 0; i < 10000; i++)
{
    var number = OrderNumbers.Generate();
    if (number is < 100000 or > 999999 || number.ToString().Length != 6)
        throw new Exception("Random order number is outside the six-digit range.");
}
if (OrderNumbers.MaximumAttempts < 2) throw new Exception("Order number collisions must be retried.");
Console.WriteLine("Passed random order number range checks.");

// Run the production-only EF schema mapping without opening a SQL connection.
var callerNow = DateTimeOffset.UtcNow;
var callerId = Guid.NewGuid();
if (!CallerEventEndpoints.Authorized(new string('s', 40), new string('s', 40)) ||
    CallerEventEndpoints.Authorized("wrong", new string('s', 40)) ||
    CallerEventEndpoints.Authorized(null, new string('s', 40)) ||
    CallerEventEndpoints.NormalizePhone("+44 (0)7123 456789") != "+447123456789" ||
    CallerEventEndpoints.NormalizePhone("0044 7123 456789") != "+447123456789" ||
    CallerEventEndpoints.NormalizePhone("07123 456789") != "+447123456789" ||
    CallerEventEndpoints.NormalizePhone("+33123456789") != "+33123456789" ||
    CallerEventEndpoints.NormalizePhone("Withheld") is not null ||
    CallerEventEndpoints.FindCustomer(new[] { new Customer { Phone = "07123456789" }, new Customer { Phone = "02079460123" } }, "+447123456789", c => c.Phone)?.Phone != "07123456789" ||
    CallerEventEndpoints.FindCustomer(new[] { new Customer { Phone = "07123456789" }, new Customer { Phone = "+447123456789" } }, "+447123456789", c => c.Phone) is not null ||
    CallerEventEndpoints.FindCustomer(new[] { new Customer { Phone = "02079460123" } }, "+447123456789", c => c.Phone) is not null ||
    !CallerEventEndpoints.Valid(new(callerId, "Withheld", callerNow, "incoming/ringing"), callerNow) ||
    !CallerEventEndpoints.Valid(new(Guid.NewGuid(), "Withheld", callerNow, "incoming/answered", callerId), callerNow) ||
    CallerEventEndpoints.Valid(new(Guid.NewGuid(), "Withheld", callerNow, "incoming/answered"), callerNow) ||
    CallerEventEndpoints.Valid(new(callerId, "07123456789", callerNow.AddMinutes(-3), "incoming/ringing"), callerNow))
    throw new Exception("Caller authentication, telephone or timestamp checks failed.");
Console.WriteLine("Passed caller event authentication, customer lookup, telephone and timestamp checks.");
var equivalentUk = new[] { "07700 900123", "07700900123", "+44 7700 900123", "0044 7700 900123", "07700-900123", "(07700) 900123" };
if (equivalentUk.Any(x => TelephoneNumbers.Normalize(x) != "+447700900123") ||
    TelephoneNumbers.Normalize("020 7946 0123") != "+442079460123" ||
    TelephoneNumbers.Normalize("+33 1 23 45 67 89") != "+33123456789" ||
    TelephoneNumbers.Normalize("07700 900") is not null ||
    TelephoneNumbers.Normalize("07700abc123") is not null ||
    TelephoneNumbers.Normalize(null) is not null ||
    TelephoneNumbers.Normalize(" ") is not null)
    throw new Exception("Canonical telephone normalisation failed.");
if (AddressKeys.Create(" Flat  1 ", " High  Street ", " London ", "NW1 8ET") !=
    AddressKeys.Create("flat 1", "high street", "london", "NW18ET") ||
    AddressKeys.Create("Flat 2", "High Street", "London", "NW1 8ET") ==
    AddressKeys.Create("Flat 1", "High Street", "London", "NW1 8ET"))
    throw new Exception("Address comparison key failed.");
Console.WriteLine("Passed canonical telephone and address comparison checks.");
using (var streamPayload = JsonDocument.Parse(CallerEventEndpoints.SerializeStreamNotification(
    new CallerNotification(callerId, callerNow, "07123456789", null, null, callerId, "ringing"))))
{
    if (streamPayload.RootElement.GetProperty("eventId").GetGuid() != callerId ||
        streamPayload.RootElement.GetProperty("callerNumber").GetString() != "07123456789")
        throw new Exception("Caller stream payload must use browser-compatible JSON names.");
}
Console.WriteLine("Passed caller stream JSON compatibility check.");
if (!CallerEventStore.CanTransition(null, "ringing") ||
    !CallerEventStore.CanTransition("ringing", "answered") ||
    !CallerEventStore.CanTransition("ringing", "missed") ||
    !CallerEventStore.CanTransition("answered", "ended") ||
    CallerEventStore.CanTransition("ringing", "ended") ||
    CallerEventStore.CanTransition("answered", "missed") ||
    CallerEventStore.CanTransition("ended", "answered") ||
    CallerEventStore.CanTransition("missed", "ringing") ||
    CallerEventStore.CanTransition("ringing", "ringing"))
    throw new Exception("Caller lifecycle transition check failed.");
Console.WriteLine("Passed caller lifecycle transitions.");

using (var model = new AniseDbContext(new DbContextOptionsBuilder<AniseDbContext>()
           .UseSqlServer("Server=localhost;Database=offline-model-check", sql => sql.UseCompatibilityLevel(150)).Options))
{
    var columns = ProductionSchemaRequirements.MappedColumns(model.Model);
    if (columns.Length == 0 || columns.Any(x => x.EndsWith('.')) ||
        columns.Length != columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() ||
        !columns.Contains("dbo.Orders.Id") ||
        !columns.Contains("dbo.WebsiteCheckouts.ReconciliationError") ||
        !columns.Contains("dbo.Refunds.Id") || !columns.Contains("dbo.CustomerAddresses.AddressProvenance"))
        throw new Exception("Production EF schema mapping returned missing or malformed column names.");
    Console.WriteLine($"Passed production EF schema mapping for {columns.Length} columns without SQL access.");
    var customer = model.Model.FindEntityType(typeof(Customer))!;
    var address = model.Model.FindEntityType(typeof(CustomerAddress))!;
    var order = model.Model.FindEntityType(typeof(Order))!;
    if (!customer.GetIndexes().Any(x => x.Properties.Select(p => p.Name).SequenceEqual([nameof(Customer.NormalizedPhone)]) && !x.IsUnique) ||
        !address.GetIndexes().Any(x => x.IsUnique && x.GetFilter() == "[IsArchived] = 0" && x.Properties.Select(p => p.Name).SequenceEqual([nameof(CustomerAddress.CustomerId), nameof(CustomerAddress.AddressKey)])) ||
        !address.GetIndexes().Any(x => x.IsUnique && x.GetFilter() == "[IsDefault] = 1 AND [IsArchived] = 0") ||
        customer.FindProperty(nameof(Customer.UpdatedAtUtc))?.IsConcurrencyToken != true ||
        address.FindProperty(nameof(CustomerAddress.UpdatedAtUtc))?.IsConcurrencyToken != true ||
        order.FindProperty(nameof(Order.CustomerAddressId))?.IsNullable != true ||
        order.GetForeignKeys().First(x => x.Properties.Any(p => p.Name == nameof(Order.CustomerAddressId))).DeleteBehavior != DeleteBehavior.Restrict)
        throw new Exception("Customer/address model constraints or nullable order relationship failed.");
    var historical = new Order { CustomerName = "Original", CustomerPhone = "07700 900123", DeliveryAddress = "Flat 1", DeliveryInstructions = "Blue door" };
    var saved = new CustomerAddress { Line1 = "Flat 1", DeliveryInstructions = "Old door" };
    if (saved.AddressProvenance is not null || AddressProvenance.ForStored(saved.AddressProvenance) != AddressProvenance.Unknown ||
        AddressProvenance.ForStored(AddressProvenance.GooglePlaces) != AddressProvenance.GooglePlaces ||
        AddressProvenance.ForStored(AddressProvenance.SavedAddress) != AddressProvenance.Unknown ||
        AddressProvenance.ForStored(AddressProvenance.TelephoneManual) != AddressProvenance.TelephoneManual ||
        AddressProvenance.CanLearn(AddressProvenance.ForStored(saved.AddressProvenance)) ||
        AddressProvenance.ForPosOrder(AddressProvenance.TelephoneManual, AddressProvenance.TelephoneManual, true) != AddressProvenance.TelephoneManual ||
        AddressProvenance.ForPosOrder(AddressProvenance.TelephoneManual, AddressProvenance.GooglePlaces, true) != AddressProvenance.GooglePlaces ||
        AddressProvenance.ForPosOrder(AddressProvenance.TelephoneManual, null, true) != AddressProvenance.Unknown ||
        AddressProvenance.ForPosOrder(AddressProvenance.TelephoneManual, null, false) != AddressProvenance.TelephoneManual)
        throw new Exception("Saved address provenance defaults or source classification failed.");
    historical.CustomerAddress = saved;
    saved.Line1 = "Flat 2";
    saved.DeliveryInstructions = "New door";
    saved.IsArchived = true;
    if (historical.CustomerName != "Original" || historical.DeliveryAddress != "Flat 1" || historical.DeliveryInstructions != "Blue door")
        throw new Exception("Order snapshots changed with saved address edits.");
    var walkIn = new Order { OrderType = OrderType.Collection };
    if (walkIn.CustomerId is not null || walkIn.CustomerAddressId is not null)
        throw new Exception("Anonymous walk-in must not need customer records.");
    Console.WriteLine("Passed customer/address constraints and historical order snapshot checks.");
}

var day1 = new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);
if (!CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "07123456789", "NW1 8ET", "10 High Street", "Flat 2") ||
    !CommerceEndpoints.ValidSavedCustomerAddress("", "07123456789", "NW1 8ET", "10 High Street", null) ||
    !CommerceEndpoints.ValidSavedCustomerAddress(null, "07123456789", "NW1 8ET", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "", "NW1 8ET", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane\nSmith", "07123456789", "NW1 8ET", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "123", "NW1 8ET", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "07123abc789", "NW1 8ET", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "07123456789", "", "10 High Street", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress("Jane Smith", "07123456789", "NW1 8ET", "", null) ||
    CommerceEndpoints.ValidSavedCustomerAddress(new string('A', 81), "07123456789", "NW1 8ET", "10 High Street", null))
    throw new Exception("Saved customer address validation checks failed.");
Console.WriteLine("Passed saved customer address validation checks.");
if (!CustomerManagement.TryParseAddress("nw1 8et\nFlat 1\nHigh Street", out var parsed) ||
    parsed.Postcode != "NW1 8ET" || parsed.Line1 != "Flat 1" || parsed.Line2 != "High Street" ||
    !CustomerManagement.TryParseAddress("NW1 8ET\nFlat 2\nHigh Street", out var otherFlat) ||
    AddressKeys.Create(parsed.Line1, parsed.Line2, "", parsed.Postcode) == AddressKeys.Create(otherFlat.Line1, otherFlat.Line2, "", otherFlat.Postcode) ||
    CustomerManagement.TryParseAddress("bad\nFlat 1\nHigh Street", out _) ||
    CustomerManagement.TryParseAddress("NW1 8ET\n", out _))
    throw new Exception("Automatic address comparison checks failed.");
Console.WriteLine("Passed automatic address comparison checks.");
if (new[] { "NW1 7AA", "nw1 7aa", "NW17AA", " NW1 7AA " }.Any(x => PostcodeDirectory.FormatPostcode(x) != "NW1 7AA") ||
    PostcodeDirectory.FormatPostcode("NW1") is not null || PostcodeDirectory.FormatPostcode("NW1 7A!") is not null ||
    PostcodeDirectory.NormalizeStreet("  High   Street ")?.Key != PostcodeDirectory.NormalizeStreet("high street")?.Key ||
    PostcodeDirectory.NormalizeStreet("High St.")?.Key == PostcodeDirectory.NormalizeStreet("High Street")?.Key ||
    PostcodeDirectory.NormalizeStreet("Flat 2") is not null ||
    !PostcodeDirectory.TryCandidate("nw1 7aa\nFlat 2\nHigh Street", out var directoryCandidate) ||
    directoryCandidate.Postcode != "NW1 7AA" || directoryCandidate.Street != "High Street" ||
    !PostcodeDirectory.TryCandidate("Flat 2, High Street, NW1 7AA", out var websiteCandidate) ||
    websiteCandidate.Key != directoryCandidate.Key ||
    PostcodeDirectory.TryCandidate("NW1 7AA\nFlat 2", out _) ||
    AddressProvenance.CanLearn(AddressProvenance.GooglePlaces) ||
    AddressProvenance.CanLearn(AddressProvenance.LocalSuggestion) ||
    AddressProvenance.CanLearn(AddressProvenance.Unknown) ||
    !AddressProvenance.CanLearn(AddressProvenance.TelephoneManual) ||
    !AddressProvenance.CanLearn(AddressProvenance.WebsiteManual))
    throw new Exception("Postcode directory normalisation and provenance checks failed.");
Console.WriteLine("Passed postcode directory normalisation and provenance checks.");
var streetCases = new (string Address, string Street)[]
{
    ("NW1 7AA\n12\nBaker Street", "Baker Street"),
    ("NW1 7AA\n12 Baker Street", "Baker Street"),
    ("12 Baker Street, NW1 7AA", "Baker Street"), // website retry with blank line 2
    ("NW1 7AA\nFlat 2, 12 Baker Street", "Baker Street"),
    ("NW1 7AA\nApartment 4B\n12 Baker Street", "Baker Street"),
    ("NW1 7AA\nGround Floor\n12 Baker Street", "Baker Street"),
    ("NW1 7AA\nFlat 2, 2nd Floor, 12 Baker Street", "Baker Street"),
    ("NW1 7AA\n12A Baker Street", "Baker Street"),
    ("NW1 7AA\n12A-14B Baker Street", "Baker Street"),
    ("NW1 7AA\n12–14 Baker Street", "Baker Street"),
    ("NW1 7AA\n12 to 14 Baker Street", "Baker Street"),
    ("NW1 7AA\n12/14 Baker Street", "Baker Street"),
    ("NW1 7AA\nFlat 2\n12 St. Martin's Lane", "St. Martin's Lane"),
    ("NW1 7AA\n12 King's-Cross Road", "King's-Cross Road"),
    ("NW1 7AA\n10 1st Avenue", "1st Avenue"),
    ("NW1 7AA\nFlat 3, Rose House\n10 High Street", "High Street"),
    ("NW1 7AA\nRose Court\n10 High Street", "High Street"),
    ("NW1 7AA\nHigh Street\nFlat 3", "High Street"), // reversed lines
    ("NW1 7AA\nHigh Street\n12", "High Street"),
    ("NW1 7AA\n10 Piccadilly", "Piccadilly"), // no conventional suffix
    ("NW1 7AA\n10 The Strand", "The Strand"),
    ("NW1 7AA\n10\nPiccadilly", "Piccadilly"),
    ("NW1 7AA\nPiccadilly\n10 Piccadilly", "Piccadilly"),
    ("NW1 7AA\n10 Piccadilly\nPiccadilly", "Piccadilly"),
    ("Flat 2, 10 Baker Street, NW1 7AA", "Baker Street"),
    ("Flat 2, Rose House, 10 Baker Street, NW1 7AA", "Baker Street")
};
foreach (var (address, expectedStreet) in streetCases)
{
    if (!PostcodeDirectory.TryCandidate(address, out var found, out var reason) ||
        found.Street != expectedStreet || reason != StreetCandidateRejection.None)
        throw new Exception($"Street extraction failed for case {Array.IndexOf(streetCases, (address, expectedStreet))}: {reason}.");
}
var rejectedStreetCases = new (string Address, StreetCandidateRejection Reason)[]
{
    ("BAD POSTCODE\n12 Baker Street", StreetCandidateRejection.InvalidPostcode),
    ("NW1 7AA\nFlat 2", StreetCandidateRejection.MissingStreetInformation),
    ("NW1 7AA\n12", StreetCandidateRejection.MissingStreetInformation),
    ("NW1 7AA\n10 Rose Court", StreetCandidateRejection.AmbiguousAddress),
    ("NW1 7AA\n10 King's Gardens", StreetCandidateRejection.AmbiguousAddress),
    ("NW1 7AA\n10 Rose Place", StreetCandidateRejection.AmbiguousAddress),
    ("NW1 7AA\n10 Baker Street\n14 High Street", StreetCandidateRejection.AmbiguousAddress),
    ("NW1 7AA\n12 Baker@Street", StreetCandidateRejection.InvalidStreetFormat),
    ("NW1 7AA\nPiccadilly", StreetCandidateRejection.MissingStreetInformation)
};
foreach (var (address, expectedReason) in rejectedStreetCases)
    if (PostcodeDirectory.TryCandidate(address, out _, out var reason) || reason != expectedReason)
        throw new Exception($"Street rejection failed for case {Array.IndexOf(rejectedStreetCases, (address, expectedReason))}: {reason}.");
if (!StreetNameExtractor.TryExtract("12A Baker Street", "Flat 2", out var extracted, out _) ||
    extracted.Display != "Baker Street" ||
    PostcodeDirectory.NormalizeStreet("  king’s  cross   ROAD ")?.Key != PostcodeDirectory.NormalizeStreet("King's Cross Road")?.Key ||
    PostcodeDirectory.TryCandidate("NW1 7AA\nFlat 2\nRose House", out _) ||
    AddressProvenance.CanLearn(AddressProvenance.GooglePlaces))
    throw new Exception("Independent street extraction, duplicate normalisation or Google provenance check failed.");
Console.WriteLine($"Passed {streetCases.Length} street extraction and {rejectedStreetCases.Length} rejection cases.");
if (AddressProvenance.ForCustomerEdit(null, true, false) != AddressProvenance.Unknown ||
    AddressProvenance.ForCustomerEdit(AddressProvenance.GooglePlaces, true, false) != AddressProvenance.GooglePlaces ||
    AddressProvenance.ForCustomerEdit(AddressProvenance.TelephoneManual, true, false) != AddressProvenance.Unknown ||
    AddressProvenance.ForCustomerEdit(AddressProvenance.GooglePlaces, true, true) != AddressProvenance.TelephoneManual ||
    AddressProvenance.ForCustomerEdit(AddressProvenance.TelephoneManual, false, false) != AddressProvenance.TelephoneManual ||
    PostcodeDirectory.IndependentBeforeGoogleCandidate("NW1 7AA\n12 Baker Street", "NW1 7AA\n12\nBaker Street", AddressProvenance.GooglePlaces) != "NW1 7AA\n12\nBaker Street" ||
    PostcodeDirectory.IndependentBeforeGoogleCandidate("NW1 7AB\n12 Baker Street", "NW1 7AA\n12 Baker Street", AddressProvenance.GooglePlaces) is not null ||
    PostcodeDirectory.IndependentBeforeGoogleCandidate("NW1 7AA\n12 Other Road", "NW1 7AA\n12 Baker Street", AddressProvenance.GooglePlaces) is not null ||
    PostcodeDirectory.IndependentBeforeGoogleCandidate("NW1 7AA\n12 Baker Street", "NW1 7AA\n12 Baker Street", AddressProvenance.LocalSuggestion) is not null ||
    PostcodeDirectory.IndependentBeforeGoogleCandidate("NW1 7AA\n12 Baker Street", "BAD\n12 Baker Street", AddressProvenance.GooglePlaces) is not null)
    throw new Exception("Customer correction provenance or independent-before-Google validation failed.");
Console.WriteLine("Passed Customer Management provenance and independent-before-Google validation checks.");
var streetLogger = new CapturingStreetLogger();
var streetConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PostcodeDirectory:Enabled"] = "true" }).Build();
foreach (var (address, _) in rejectedStreetCases)
    await PostcodeDirectory.LearnAfterOrderAsync(null!, address, AddressProvenance.TelephoneManual, streetConfig, streetLogger);
await PostcodeDirectory.LearnAfterOrderAsync(null!, "NW1 7AA\n12 Baker Street", AddressProvenance.GooglePlaces, streetConfig, streetLogger);
if (!streetLogger.Reasons.SequenceEqual(rejectedStreetCases.Select(x => x.Reason).Append(StreetCandidateRejection.IneligibleAddressProvenance)) ||
    streetLogger.Messages.Any(message => message.Contains("Baker", StringComparison.OrdinalIgnoreCase) || message.Contains("NW1", StringComparison.OrdinalIgnoreCase)))
    throw new Exception("Street rejection logs lacked structured reasons or contained address details.");
Console.WriteLine("Passed structured street rejection logging and Google provenance checks.");
var historicalStreetRecords = new[]
{
    new HistoricalStreetRecord("NW1 7AA\n12 Baker Street", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n14 Baker Street", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("18 Baker Street, NW1 7AA", AddressProvenance.WebsiteManual, "Website cash"),
    new HistoricalStreetRecord("NW1 7AA\n12 River Road", AddressProvenance.WebsiteManual, "Website Stripe"),
    new HistoricalStreetRecord("NW1 7AA\n12\nMill Lane", AddressProvenance.TelephoneManual, "Saved address"),
    new HistoricalStreetRecord("NW1 7AA\n12 High Street", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 West Road", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 Old Road", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 Unknown Way", null, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 Google Road", AddressProvenance.GooglePlaces, "Saved address"),
    new HistoricalStreetRecord("NW1 7AA\n12 Local Road", AddressProvenance.LocalSuggestion, "Saved address"),
    new HistoricalStreetRecord("NW1 7AA\n12 Failed Road", AddressProvenance.WebsiteManual, "Website Stripe", PaymentValid: false),
    new HistoricalStreetRecord("NW1 7AA\n12 Cancelled Road", AddressProvenance.WebsiteManual, "Website cash", ValidOrder: false),
    new HistoricalStreetRecord("NW1 7AA\n12 Collection Road", AddressProvenance.WebsiteManual, "Website cash", IsDelivery: false),
    new HistoricalStreetRecord("BAD\n12 Invalid Road", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 Rose Court", AddressProvenance.TelephoneManual, "POS telephone"),
    new HistoricalStreetRecord("NW1 7AA\n12 Legacy Road", AddressProvenance.Unknown, "Website cash"),
    new HistoricalStreetRecord("NW1 7AA\n12 Legacy Street", null, "Website Stripe")
};
var existingStreets = new[]
{
    new PostcodeStreet { Postcode = "NW1 7AA", NormalizedPostcode = "NW17AA", StreetName = "High Street", NormalizedStreetName = "HIGH STREET" },
    new PostcodeStreet { Postcode = "NW1 7AA", NormalizedPostcode = "NW17AA", StreetName = "West Road", NormalizedStreetName = "WEST ROAD", IsSuppressed = true },
    new PostcodeStreet { Postcode = "NW1 7AA", NormalizedPostcode = "NW17AA", StreetName = "New Road", NormalizedStreetName = "NEW ROAD", DataSource = "ManualVerified" }
};
var correction = new PostcodeStreetAudit { Action = "Edit", PreviousValue = "NW1 7AA | Old Road | active", NewValue = "NW1 7AA | New Road | active" };
if (!PostcodeDirectory.WasManuallyCorrected("NW1 7AA", "OLD ROAD", [(correction.PreviousValue, correction.NewValue)]) ||
    PostcodeDirectory.WasManuallyCorrected("NW1 7AA", "NEW ROAD", [(correction.PreviousValue, correction.NewValue)]) ||
    PostcodeDirectory.WasManuallyCorrected("NW1 7AB", "OLD ROAD", [(correction.PreviousValue, correction.NewValue)]) ||
    PostcodeDirectory.WasManuallyCorrected("NW1 7AA", "OLD ROAD", [("NW1 7AA | Old Road | active", "NW1 7AA | Old Road | suppressed")]))
    throw new Exception("Automatic learning did not respect management street corrections.");
var recovery = HistoricalStreetRecovery.Analyze(historicalStreetRecords, existingStreets, [correction]);
if (HistoricalStreetRecovery.VerifiedCheckoutAddress("{\"OrderType\":1,\"DeliveryAddress\":\"NW1 7AA\\n12 River Road\",\"addressProvenance\":\"WebsiteManual\"}") != "NW1 7AA\n12 River Road" ||
    HistoricalStreetRecovery.VerifiedCheckoutAddress("{\"OrderType\":1,\"DeliveryAddress\":\"NW1 7AA\\n12 River Road\"}") is not null ||
    HistoricalStreetRecovery.VerifiedCheckoutAddress("{\"OrderType\":0,\"DeliveryAddress\":\"NW1 7AA\\n12 River Road\",\"addressProvenance\":\"WebsiteManual\"}") is not null)
    throw new Exception("Stripe snapshot provenance validation failed.");
if (recovery.TotalExamined != 18 || recovery.EligibleRecords != 8 || recovery.UniqueCombinations != 6 ||
    recovery.NewCombinations != 3 || recovery.ExistingMatches != 1 || recovery.SuppressedCombinations != 1 ||
    recovery.CorrectedCombinations != 1 || recovery.UnknownProvenance != 3 || recovery.InvalidOrAmbiguous != 2 ||
    recovery.Candidates.Single(x => x.StreetName == "Baker Street").SupportingRecords != 3 ||
    recovery.Candidates.Single(x => x.StreetName == "Old Road").Status != "Corrected" ||
    recovery.Candidates.Any(x => x.StreetName.Contains("Google", StringComparison.Ordinal)))
    throw new Exception("Historical recovery eligibility, deduplication or management safeguards failed.");
Console.WriteLine("Passed historical recovery preview eligibility, deduplication and correction safeguards.");
var failedSaveLogger = new CapturingStreetLogger();
if (await PostcodeDirectory.LearnAfterSaveAsync(null!, "NW1 7AA\n12 Baker Street", AddressProvenance.GooglePlaces,
        streetConfig, failedSaveLogger) != DirectoryLearningResult.Rejected ||
    await PostcodeDirectory.LearnAfterSaveAsync(null!, "NW1 7AA\n12 Baker Street", AddressProvenance.TelephoneManual,
        streetConfig, failedSaveLogger) != DirectoryLearningResult.Failed ||
    !failedSaveLogger.Reasons.SequenceEqual(new[] { StreetCandidateRejection.IneligibleAddressProvenance,
        StreetCandidateRejection.DatabaseLearningFailure }))
    throw new Exception("Save-address learning did not isolate ineligible sources or database failures.");
if (await PostcodeDirectory.LearnIndependentBeforeGoogleAsync(null!, "NW1 7AA\n12 Baker Street",
        "NW1 7AA\n12 Other Road", AddressProvenance.GooglePlaces, streetConfig, failedSaveLogger) != DirectoryLearningResult.Rejected ||
    await PostcodeDirectory.LearnIndependentBeforeGoogleAsync(null!, "NW1 7AA\n12 Baker Street",
        "NW1 7AA\n12 Baker Street", AddressProvenance.GooglePlaces, streetConfig, failedSaveLogger) != DirectoryLearningResult.Failed)
    throw new Exception("Google-assisted learning did not reject mismatches or isolate post-commit failures.");
Console.WriteLine("Passed Save-address provenance and learning-failure isolation checks.");
var day2 = day1.AddDays(1);
var confirmedPayment = ReportEndpoints.IsConfirmedPayment.Compile();
if (confirmedPayment(new Payment { Status = PaymentStatus.Pending, PaidAtUtc = day1, Amount = 99m }) ||
    confirmedPayment(new Payment { Status = PaymentStatus.Paid, Amount = 99m }) ||
    !confirmedPayment(new Payment { Status = PaymentStatus.Paid, PaidAtUtc = day2, Amount = 10m }) ||
    !confirmedPayment(new Payment { Status = PaymentStatus.RefundPending, PaidAtUtc = day1, Amount = 10m }) ||
    !confirmedPayment(new Payment { Status = PaymentStatus.Refunded, PaidAtUtc = day1, Amount = 10m }))
    throw new Exception("Confirmed payment eligibility checks failed.");
var reportOrders = new[]
{
    new ReportEndpoints.ReportOrder(day1.AddHours(10), OrderType.Collection, OrderStatus.Completed, 10m, true),
    new ReportEndpoints.ReportOrder(day1.AddHours(11), OrderType.Delivery, OrderStatus.Cancelled, 20m, true),
    new ReportEndpoints.ReportOrder(day1.AddHours(12), OrderType.Collection, OrderStatus.Ready, 8m, false),
    new ReportEndpoints.ReportOrder(day2.AddHours(9), OrderType.Delivery, OrderStatus.Completed, 15m, true)
};
var reportPayments = new[]
{
    new ReportEndpoints.ReportPayment(day2.AddHours(1), PaymentMethod.Cash, 10m),
    new ReportEndpoints.ReportPayment(day1.AddHours(11), PaymentMethod.Card, 20m),
    new ReportEndpoints.ReportPayment(day2.AddHours(9), PaymentMethod.Online, 15m)
};
var reportRefunds = new[]
{
    new ReportEndpoints.ReportRefund(day1.AddHours(12), day2.AddHours(2), PaymentMethod.Card, RefundStatus.Completed, 5m),
    new ReportEndpoints.ReportRefund(day2.AddHours(3), day2.AddHours(3), PaymentMethod.Card, RefundStatus.Completed, 7m),
    new ReportEndpoints.ReportRefund(day2.AddHours(4), null, PaymentMethod.Card, RefundStatus.Pending, 8m)
};
var firstReport = ReportEndpoints.Calculate(day1, day2, 0, reportOrders, reportPayments, reportRefunds);
var secondReport = ReportEndpoints.Calculate(day2, day2.AddDays(1), 0, reportOrders, reportPayments, reportRefunds);
var boundaryReport = ReportEndpoints.Calculate(day1, day2, 60, reportOrders,
    [new ReportEndpoints.ReportPayment(day1.AddMinutes(30), PaymentMethod.Cash, 4m)], []);
if (boundaryReport.Days.Any(d => d.PaidSales == 4m && d.Date != DateOnly.FromDateTime(day1.AddDays(-1).Date)))
    throw new Exception("Trading-day offset check failed.");
if (firstReport.OrderCount != 2 || firstReport.CollectionOrders != 2 || firstReport.DeliveryOrders != 0 ||
    firstReport.GrossSales != 18m || firstReport.PendingSales != 8m || firstReport.CashSales != 0m ||
    firstReport.CardSales != 20m || firstReport.CompletedRefunds != 0m || firstReport.NetPaidTakings != 20m ||
    firstReport.CancelledOrders != 1 || firstReport.Days.Single().PaidSales != 20m ||
    secondReport.OrderCount != 1 || secondReport.CashSales != 10m || secondReport.CardSales != 15m ||
    secondReport.CompletedRefunds != 12m || secondReport.PendingRefunds != 8m ||
    secondReport.NetPaidTakings != 13m || secondReport.Days.Single().PaidSales != 25m)
    throw new Exception("Payment, cancelled order, partial refund or trading-day reporting checks failed.");
var splitReport = ReportEndpoints.Calculate(day1, day2, 0, [],
    [new(day1, PaymentMethod.Card, 10m), new(day1, PaymentMethod.SumUp, 20m),
     new(day1, PaymentMethod.Stripe, 30m), new(day1, PaymentMethod.Online, 5m)], []);
if (splitReport.CardSales != 65m || splitReport.OtherCardSales != 15m ||
    splitReport.SumUpSales != 20m || splitReport.StripeSales != 30m || splitReport.NetPaidTakings != 65m)
    throw new Exception("Split card payment reporting checks failed.");
Console.WriteLine("Passed payment-date, refund-date, cancelled order, partial refund and unpaid-order reporting checks.");
var endOfDay = ReportEndpoints.CalculateEndOfDay(
    [new(PaymentMethod.Stripe, "StripeCheckout", 40m), new(PaymentMethod.Cash, "WebsiteCash", 15m),
     new(PaymentMethod.Cash, null, 20m), new(PaymentMethod.SumUp, null, 30m),
     new(PaymentMethod.Card, null, 10m), new(PaymentMethod.Stripe, "Stripe", 25m)],
    [new(PaymentMethod.Stripe, "StripeCheckout", 5m), new(PaymentMethod.Cash, "WebsiteCash", 2m),
     new(PaymentMethod.Cash, null, 3m), new(PaymentMethod.SumUp, null, 4m),
     new(PaymentMethod.Card, null, 1m), new(PaymentMethod.Stripe, "Stripe", 6m)]);
if (endOfDay.WebsiteCard != 35m || endOfDay.WebsiteCash != 13m || endOfDay.PosCash != 17m ||
    endOfDay.SumUp != 26m || endOfDay.PosCard != 9m || endOfDay.RecordedPosStripe != 19m)
    throw new Exception("End-of-day source or refund allocation failed.");
Console.WriteLine("Passed end-of-day channel and refund allocation checks.");

var corsOptions = new CorsOptions();
WebsiteCors.Configure(corsOptions);
var websiteOrigins = new[]
{
    "https://www.loveanise.co.uk",
    "https://loveanise.co.uk",
    "https://www.staging.loveanise.co.uk",
    "https://staging.loveanise.co.uk"
};
var menuCors = corsOptions.GetPolicy("PublicWebsiteMenu")!;
var checkoutCors = corsOptions.GetPolicy("PublicWebsiteCheckout")!;
if (websiteOrigins.Any(origin => !menuCors.Origins.Contains(origin)) ||
    websiteOrigins.Any(origin => !checkoutCors.Origins.Contains(origin)) ||
    menuCors.Origins.Contains("https://unsupported.example") ||
    !new HashSet<string>(menuCors.Methods).SetEquals(new[] { "GET" }) ||
    !new HashSet<string>(checkoutCors.Methods).SetEquals(new[] { "POST" }) ||
    !new HashSet<string>(checkoutCors.Headers).SetEquals(new[] { "Content-Type" }) ||
    menuCors.AllowAnyOrigin || checkoutCors.AllowAnyOrigin)
    throw new Exception("Website CORS origin, method or header policy checks failed.");
Console.WriteLine("Passed website CORS origin, method, header and unsupported-origin checks.");


if (PromoCodes.NormalizePhone("07123 456789") != PromoCodes.NormalizePhone("+44 7123 456789") ||
    PromoCodes.NormalizePhone("0044 7123 456789") != "+447123456789" ||
    PromoCodes.NormalizePhone("+44 (0)7123 456789") != "+447123456789" ||
    PromoCodes.NormalizePhone("020 7916 4976") != 
    PromoCodes.NormalizePhone("+44 20 7916 4976"))
    throw new Exception("Promo phone normalization failed.");
Console.WriteLine("Passed promo phone normalization checks.");

var productA = Guid.NewGuid(); var productB = Guid.NewGuid(); var category = Guid.NewGuid();
var promotionItems = new List<PromotionItem> { new(productA, new[] { category }, 10m, 2), new(productB, Array.Empty<Guid>(), 5m, 1) };
PromotionRule Rule(PromotionKind kind) => new(Guid.NewGuid(), "Offer", kind, PromotionAudience.All, PromotionFulfilment.Both, 0, 10, productA, category, 12, new[] { new BundleRequirement(productA, 1), new BundleRequirement(productB, 1) });
if (PromotionCalculator.Evaluate(Rule(PromotionKind.ItemDiscount), promotionItems, 25m, 3m, OrderType.Delivery, false)?.FoodDiscount != 2m ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.CategoryDiscount), promotionItems, 25m, 3m, OrderType.Delivery, false)?.FoodDiscount != 2m ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.FreeItem), promotionItems, 25m, 3m, OrderType.Delivery, false)?.FoodDiscount != 10m ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.Bundle), promotionItems, 25m, 3m, OrderType.Delivery, false)?.FoodDiscount != 3m ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.FreeDelivery), promotionItems, 25m, 3m, OrderType.Collection, false)?.Total != 0m ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.ItemDiscount) with { Audience = PromotionAudience.Existing }, promotionItems, 25m, 3m, OrderType.Collection, false) != null)
    throw new Exception("Promotion pricing checks failed.");
var choiceRule = Rule(PromotionKind.Bundle) with { BundleItems = new[] { new BundleRequirement(productA, 1) }, ChoiceProducts = new[] { productB }, ChoiceQuantity = 1, BundlePrice = 12m };
if (PromotionCalculator.Evaluate(choiceRule, promotionItems, 25m, 3m, OrderType.Delivery, false)?.FoodDiscount != 3m ||
    PromotionCalculator.Evaluate(choiceRule with { ChoiceQuantity = 2 }, promotionItems, 25m, 3m, OrderType.Delivery, false) != null ||
    PromotionCalculator.Evaluate(Rule(PromotionKind.FreeDelivery) with { Fulfilment = PromotionFulfilment.Delivery }, promotionItems, 25m, 3m, OrderType.Collection, false) != null ||
    PromotionCalculator.Best(new[] { Rule(PromotionKind.ItemDiscount), Rule(PromotionKind.FreeItem) }, promotionItems, 3m, OrderType.Delivery, false)?.Total != 10m)
    throw new Exception("Promotion bundle or selection checks failed.");
Console.WriteLine("Passed promotion pricing checks.");

var legacyCheckout = new WebsiteOrderEndpoints.WebsiteCashOrder(Guid.NewGuid(), OrderType.Collection, "Test", "07123456789", null, null, null, new List<WebsiteOrderEndpoints.WebsiteOrderLine>(), 0m);
if (System.Text.Json.JsonSerializer.Serialize(legacyCheckout).Contains("IsReturningCustomer") ||
    !System.Text.Json.JsonSerializer.Serialize(legacyCheckout with { IsReturningCustomer = true }).Contains("IsReturningCustomer"))
    throw new Exception("Checkout reference compatibility check failed.");
Console.WriteLine("Passed checkout reference compatibility checks.");

var displayNow = DateTimeOffset.UtcNow;
var displaySettings = new PromotionSettings("Sale", null, true, false, false, PromotionKind.ItemDiscount,
    PromotionAudience.Existing, PromotionFulfilment.Delivery, 15m, 10m, productA, null, 0m, new List<BundleRequirement>());
if (!PromotionEndpoints.EligibleItemDiscount(displaySettings, displayNow, true, OrderType.Delivery) ||
    PromotionEndpoints.EligibleItemDiscount(displaySettings, displayNow, false, OrderType.Delivery) ||
    PromotionEndpoints.EligibleItemDiscount(displaySettings, displayNow, true, OrderType.Collection) ||
    PromotionEndpoints.EligibleItemDiscount(displaySettings with { EndsAtUtc = displayNow }, displayNow, true, OrderType.Delivery) ||
    PromotionEndpoints.EligibleItemDiscount(displaySettings with { Kind = PromotionKind.FreeItem }, displayNow, true, OrderType.Delivery))
    throw new Exception("Item discount visibility checks failed.");
Console.WriteLine("Passed item discount visibility checks.");

var accepted = new HashSet<(OrderStatus, OrderStatus)>
{
    (OrderStatus.Draft, OrderStatus.Preparing),
    (OrderStatus.Placed, OrderStatus.Preparing),
    (OrderStatus.Accepted, OrderStatus.Preparing),
    (OrderStatus.Preparing, OrderStatus.Ready),
    (OrderStatus.Ready, OrderStatus.Completed)
};
var statuses = Enum.GetValues<OrderStatus>().Append((OrderStatus)999).ToArray();
var checks = 0;
foreach (var from in statuses)
foreach (var to in statuses)
{
    if (OrderQueueEndpoints.CanTransition(from, to) != accepted.Contains((from, to)))
        throw new Exception($"Unexpected transition permission: {from} -> {to}");
    checks++;
}
Console.WriteLine($"Passed {checks} transition checks, including skipped stages, repeats, terminal states and invalid status values.");

if (!OrderQueueEndpoints.CanStartDelivery(OrderType.Delivery, OrderStatus.Ready, false, false) ||
    !OrderQueueEndpoints.CanStartDelivery(OrderType.Delivery, OrderStatus.Ready, false, true) ||
    !OrderQueueEndpoints.CanStartDelivery(OrderType.Delivery, OrderStatus.Ready, true, true) ||
    OrderQueueEndpoints.CanStartDelivery(OrderType.Delivery, OrderStatus.Ready, true, false) ||
    OrderQueueEndpoints.CanStartDelivery(OrderType.Collection, OrderStatus.Ready, false, false) ||
    OrderQueueEndpoints.CanStartDelivery(OrderType.Delivery, OrderStatus.Preparing, false, false))
    throw new Exception("Delivery handoff eligibility did not preserve unpaid POS cash delivery and website payment checks.");
Console.WriteLine("Passed unpaid POS delivery handoff eligibility checks.");

if (!StripePaymentEndpoints.IsConfirmedPayment("succeeded", "gbp", 1850, 18.50m) ||
    StripePaymentEndpoints.IsConfirmedPayment("processing", "gbp", 1850, 18.50m) ||
    StripePaymentEndpoints.IsConfirmedPayment("succeeded", "usd", 1850, 18.50m) ||
    StripePaymentEndpoints.IsConfirmedPayment("succeeded", "gbp", 1800, 18.50m) ||
    StripePaymentEndpoints.IsConfirmedPayment("succeeded", "gbp", 0, 0m))
    throw new Exception("Stripe payment confirmation checks failed.");
Console.WriteLine("Passed Stripe payment confirmation checks.");

if (!StripePaymentEndpoints.CanStartNewAttempt("canceled", false) ||
    StripePaymentEndpoints.CanStartNewAttempt("canceled", true) ||
    StripePaymentEndpoints.CanStartNewAttempt("requires_payment_method", false) ||
    StripePaymentEndpoints.CanStartNewAttempt("processing", false) ||
    StripePaymentEndpoints.CanStartNewAttempt("succeeded", false) ||
    StripePaymentEndpoints.CanStartNewAttempt(null, false))
    throw new Exception("Stripe retry eligibility checks failed.");
Console.WriteLine("Passed Stripe retry eligibility checks.");

var now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
var payload = "{\"id\":\"evt_test\"}";
var key = "whsec_test";
var signed = $"{now.ToUnixTimeSeconds()}.{payload}";
var digest = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
    System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(signed)));
var header = $"t={now.ToUnixTimeSeconds()},v1={digest}";
if (!WebsiteCheckoutValidation.VerifyStripeSignature(payload, header, key, now, TimeSpan.FromMinutes(5)) ||
    WebsiteCheckoutValidation.VerifyStripeSignature(payload + " ", header, key, now, TimeSpan.FromMinutes(5)) ||
    WebsiteCheckoutValidation.VerifyStripeSignature(payload, header, key, now.AddMinutes(6), TimeSpan.FromMinutes(5)) ||
    WebsiteCheckoutValidation.VerifyStripeSignature(payload, header + ",t=1", key, now, TimeSpan.FromMinutes(5)))
    throw new Exception("Webhook signature validation failed.");
if (!WebsiteCheckoutValidation.IsInDeliveryArea(51.5435, -0.1493, 51.5435, -0.1493, 2) ||
    WebsiteCheckoutValidation.IsInDeliveryArea(51.5435, -0.1493, 51.60, -0.1493, 2) ||
    WebsiteCheckoutValidation.IsInDeliveryArea(double.NaN, 0, 0, 0, 2))
    throw new Exception("Delivery area validation failed.");
Console.WriteLine("Passed website checkout signature and delivery checks.");

if (!WebsiteCheckoutValidation.ValidName("Jean O’Neil") || WebsiteCheckoutValidation.ValidName("   ") ||
    !WebsiteCheckoutValidation.ValidPhone("+44 20 7916 4976") || WebsiteCheckoutValidation.ValidPhone("123") ||
    !WebsiteCheckoutValidation.ValidAddressLine("1 Kent House", true) || WebsiteCheckoutValidation.ValidAddressLine("  ", true) ||
    !WebsiteCheckoutValidation.ValidAddressLine("", false) ||
    !WebsiteCheckoutValidation.ValidPostcode("NW1 8ET") || WebsiteCheckoutValidation.ValidPostcode("not a postcode"))
    throw new Exception("Customer details validation failed.");
Console.WriteLine("Passed customer details validation checks.");

var checkoutId = Guid.NewGuid();
var eventJson = System.Text.Json.JsonSerializer.Serialize(new { type = "checkout.session.completed", livemode = false, data = new { @object = new { @object = "checkout.session", livemode = false, id = "cs_test_123", payment_status = "paid", currency = "gbp", amount_total = 1850, client_reference_id = checkoutId.ToString() } } });
using (var validEvent = System.Text.Json.JsonDocument.Parse(eventJson))
{
    var paidSession = WebsiteStripeWebhook.ReadPaidSession(validEvent.RootElement);
    if (paidSession is null || paidSession.CheckoutId != checkoutId || paidSession.AmountPence != 1850)
        throw new Exception("Valid Stripe webhook was not recognised.");
}
foreach (var invalid in new[] { eventJson.Replace("\"paid\"", "\"unpaid\""), eventJson.Replace("\"gbp\"", "\"usd\""), eventJson.Replace("\"livemode\":false", "\"livemode\":true"), eventJson.Replace("cs_test_123", "cs_live_123") })
{
    using var invalidEvent = System.Text.Json.JsonDocument.Parse(invalid);
    if (WebsiteStripeWebhook.ReadPaidSession(invalidEvent.RootElement) is not null)
        throw new Exception("Invalid Stripe webhook was accepted.");
}
Console.WriteLine("Passed paid Stripe webhook event validation checks.");

var liveEventJson = eventJson.Replace("cs_test_123", "cs_live_123").Replace("\"livemode\":false", "\"livemode\":true");
using (var liveEvent = System.Text.Json.JsonDocument.Parse(liveEventJson))
{
    if (WebsiteStripeWebhook.ReadPaidSession(liveEvent.RootElement, true)?.CheckoutId != checkoutId ||
        WebsiteStripeWebhook.ReadPaidSession(liveEvent.RootElement, false) is not null)
        throw new Exception("Live Stripe webhook mode isolation failed.");
}
var liveConfig = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
    ["WebsiteCheckout:StripeMode"] = "live", ["Stripe:SecretKey"] = "sk_live_example",
    ["WebsiteCheckout:StripeWebhookSecret"] = "whsec_example",
    ["WebsiteCheckout:StripeSuccessUrl"] = "https://www.loveanise.co.uk/order-status.html",
    ["WebsiteCheckout:StripeCancelUrl"] = "https://www.loveanise.co.uk/stripe-cancelled.html"
}).Build();
var productionHost = new TestPushEnvironment { EnvironmentName = "Production" };
var stagingHost = new TestPushEnvironment { EnvironmentName = "Staging" };
if (WebsiteStripeMode.From(liveConfig, productionHost)?.Live != true || WebsiteStripeMode.From(liveConfig, stagingHost) is not null)
    throw new Exception("Live Stripe configuration isolation failed.");
liveConfig["Stripe:SecretKey"] = "sk_test_example";
if (WebsiteStripeMode.From(liveConfig, productionHost) is not null)
    throw new Exception("Production accepted test Stripe keys.");
Console.WriteLine("Passed live/test Stripe configuration isolation checks.");
var directSessionJson = System.Text.Json.JsonSerializer.Serialize(new { id = "cs_test_123", livemode = false,
    payment_status = "paid", currency = "gbp", amount_total = 1850, client_reference_id = checkoutId.ToString("D") });
using (var directSession = System.Text.Json.JsonDocument.Parse(directSessionJson))
{
    if (!WebsiteStripeReconciliationWorker.TryPaidSession(directSession.RootElement, checkoutId, new WebsiteStripeMode(false), out var recovered) || recovered?.AmountPence != 1850 ||
        WebsiteStripeReconciliationWorker.TryPaidSession(directSession.RootElement, checkoutId, new WebsiteStripeMode(true), out _) ||
        WebsiteStripeReconciliationWorker.TryPaidSession(directSession.RootElement, Guid.NewGuid(), new WebsiteStripeMode(false), out _))
        throw new Exception("Stripe reconciliation identity or mode checks failed.");
}
Console.WriteLine("Passed direct Stripe reconciliation identity checks.");

var refundSession = System.Text.Json.JsonSerializer.Serialize(new { id = "cs_test_123", livemode = false, currency = "gbp", amount_total = 650,
    payment_intent = new { latest_charge = new { id = "ch_test_123", currency = "gbp", amount = 650, amount_refunded = 650, refunded = true } } });
using (var refundDocument = System.Text.Json.JsonDocument.Parse(refundSession))
{
    if (!OrderQueueEndpoints.HasFullRefund(refundDocument.RootElement, "cs_test_123", 6.50m) ||
        OrderQueueEndpoints.HasFullRefund(refundDocument.RootElement, "cs_test_wrong", 6.50m) ||
        OrderQueueEndpoints.HasFullRefund(refundDocument.RootElement, "cs_test_123", 7m))
        throw new Exception("Stripe refund amount verification failed.");
}
using (var succeeded = System.Text.Json.JsonDocument.Parse("{\"has_more\":false,\"data\":[{\"status\":\"succeeded\",\"currency\":\"gbp\",\"amount\":650}]}"))
using (var pending = System.Text.Json.JsonDocument.Parse("{\"has_more\":false,\"data\":[{\"status\":\"pending\",\"currency\":\"gbp\",\"amount\":650}]}"))
using (var partial = System.Text.Json.JsonDocument.Parse("{\"has_more\":false,\"data\":[{\"status\":\"succeeded\",\"currency\":\"gbp\",\"amount\":300}]}"))
using (var paginated = System.Text.Json.JsonDocument.Parse("{\"has_more\":true,\"data\":[{\"status\":\"succeeded\",\"currency\":\"gbp\",\"amount\":650}]}"))
{
    if (!OrderQueueEndpoints.HasSuccessfulRefunds(succeeded.RootElement, 650) ||
        OrderQueueEndpoints.HasSuccessfulRefunds(pending.RootElement, 650) ||
        OrderQueueEndpoints.HasSuccessfulRefunds(partial.RootElement, 650) ||
        OrderQueueEndpoints.HasSuccessfulRefunds(paginated.RootElement, 650))
        throw new Exception("Stripe refund status verification failed.");
}
Console.WriteLine("Passed full and completed Stripe refund validation checks.");

if (!AnisePOS.Api.Email.GmailConfirmationSender.ValidAddress("customer@example.com") ||
    AnisePOS.Api.Email.GmailConfirmationSender.ValidAddress("customer@example.com\r\nBcc:other@example.com") ||
    AnisePOS.Api.Email.GmailConfirmationSender.ValidAddress("Customer <customer@example.com>") ||
    AnisePOS.Api.Email.GmailConfirmationSender.ValidAddress("not-an-email"))
    throw new Exception("Confirmation email address validation failed.");
Console.WriteLine("Passed confirmation email address validation checks.");

var receipt = AnisePOS.Api.Email.GmailConfirmationSender.Compose(42, "https://example.test/#secret", OrderType.Delivery,
    new DateTimeOffset(2026, 11, 20, 18, 30, 0, TimeSpan.Zero));
if (!receipt.Subject.Contains("#42 accepted") || !receipt.Body.Contains("Estimated delivery: 18:30") ||
    !receipt.Body.Contains("https://example.test/#secret") || !receipt.Body.Contains("expires 24 hours after ordering"))
    throw new Exception("Initial order receipt must include the private tracking link and its expiry.");
var collectionReceipt = AnisePOS.Api.Email.GmailConfirmationSender.Compose(43, "https://example.test/#secret", OrderType.Collection,
    new DateTimeOffset(2026, 11, 20, 18, 15, 0, TimeSpan.Zero));
if (!collectionReceipt.Body.Contains("Estimated collection: 18:15"))
    throw new Exception("Collection confirmation must include the accepted ETA.");

var veganLine = new OrderLine { ProductName = "Vegetable Spring Rolls", VariantName = "Regular", Quantity = 2, IsVegan = true,
    Notes = "Extra crispy", Modifiers = new List<OrderLineModifier> { new() { ModifierName = "Chilli sauce" } } };
var chickenLine = new OrderLine { ProductName = "Chicken Chow Mein", VariantName = "Regular", Quantity = 1 };
var kitchenTicket = AnisePOS.Api.Printing.ReceiptPrinter.Format(new Order { OrderNumber = 7, Lines = new List<OrderLine> { veganLine, chickenLine } }, true);
var kitchenText = System.Text.Encoding.ASCII.GetString(kitchenTicket);
if (!kitchenText.Contains("2 x [V] Vegetable Spring Rolls") || !kitchenText.Contains("1 x Chicken Chow Mein") ||
    !kitchenText.Contains("  + Chilli sauce") || !kitchenText.Contains("  NOTE: Extra crispy") || kitchenText.Contains("? Vegetable"))
    throw new Exception("Kitchen receipt vegan marker or line details failed.");
var customerReceipt = System.Text.Encoding.ASCII.GetString(AnisePOS.Api.Printing.ReceiptPrinter.Format(new Order { OrderNumber = 8, Lines = new List<OrderLine> { veganLine } }, false));
if (customerReceipt.Contains("[V]") || !customerReceipt.Contains("2 x Vegetable Spring Rolls"))
    throw new Exception("Customer receipt vegan formatting changed unexpectedly.");
Console.WriteLine("Passed vegan kitchen receipt and customer receipt compatibility checks.");

var sectorSettings = new DeliverySettings { RadiusMiles = 1, Fee = 2m, SectorsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new DeliverySector("NW1 8", 3.50m), new DeliverySector("N1 1", 0m) }) };
var nearby = DeliverySettingsForWebsite.Decide(sectorSettings, "nw1 8et", 51.5434592, -0.1492259);
var lowerSector = DeliverySettingsForWebsite.Decide(sectorSettings, "N1 1AA", 51.5434592, -0.1492259);
var unmatched = DeliverySettingsForWebsite.Decide(sectorSettings, "NW1 9AA", 51.5434592, -0.1492259);
var outside = DeliverySettingsForWebsite.Decide(sectorSettings, "NW1 8ET", 51.5724, -0.1492259);
if (DeliverySettingsForWebsite.NormalizeSector(" nw1 8 ") != "NW1 8" ||
    DeliverySettingsForWebsite.SectorFromPostcode("nw18et") != "NW1 8" ||
    nearby?.Fee != 3.50m || nearby.RequiresApproval || lowerSector?.Fee != 2m || unmatched?.Fee != 2m ||
    outside?.Fee != 3.50m || !outside.RequiresApproval ||
    DeliverySettingsForWebsite.Decide(sectorSettings, "NW1 8ET", 51.60, -0.1492259) != null)
    throw new Exception("Delivery distance, sector and approval checks failed.");
Console.WriteLine("Passed delivery distance, postcode fee and approval checks.");

var permissionError = CommerceEndpoints.ParseGoogleRouteError("{\"error\":{\"status\":\"PERMISSION_DENIED\",\"message\":\"Requests from IP 203.0.113.10 to NW3 3AX are blocked\"}}");
if (permissionError.Status != "PERMISSION_DENIED" ||
    CommerceEndpoints.ClassifyGoogleRouteError(403, permissionError.Status) != "ApiRestriction" ||
    !CommerceEndpoints.SanitizeGoogleRouteMessage(permissionError.Message, "NW3 3AX", null).Contains("[redacted-destination]") ||
    CommerceEndpoints.ClassifyGoogleRouteError(400, "INVALID_ARGUMENT") != "InvalidRequest" ||
    CommerceEndpoints.ClassifyGoogleRouteError(429, "RESOURCE_EXHAUSTED") != "Quota" ||
    CommerceEndpoints.ClassifyGoogleRouteError(503, "UNAVAILABLE") != "NetworkOrGoogleUnavailable")
    throw new Exception("Google Routes error parsing or categorisation checks failed.");
if (!System.Text.Json.JsonSerializer.Serialize(new DrivingRouteRequest("NW3 3AX", null, null)).Contains("NW3 3AX") ||
    !System.Text.Json.JsonSerializer.Serialize(new DrivingRouteRequest(null, null, "ChIJtest-place-id")).Contains("ChIJtest-place-id"))
    throw new Exception("Google Routes postcode and Place ID request checks failed.");
Console.WriteLine("Passed Google Routes error, postcode-only and Place ID request checks.");
var bandSettings = new DeliverySettings { RadiusMiles = 2, Fee = 4m, RadiusBandsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new DeliveryRadiusBand(2, 4m), new DeliveryRadiusBand(1, 2m) }), SectorsJson = sectorSettings.SectorsJson };
var innerBand = DeliverySettingsForWebsite.Decide(bandSettings, "NW1 9AA", 51.5434592, -0.1492259);
var outerBand = DeliverySettingsForWebsite.Decide(bandSettings, "NW1 9AA", 51.565, -0.1492259);
var bandApproval = DeliverySettingsForWebsite.Decide(bandSettings, "NW1 9AA", 51.58, -0.1492259);
var bandSector = DeliverySettingsForWebsite.Decide(bandSettings, "NW1 8ET", 51.5434592, -0.1492259);
if (innerBand?.Fee != 2m || innerBand.RequiresApproval || outerBand?.Fee != 4m || outerBand.RequiresApproval || bandApproval?.Fee != 4m || !bandApproval.RequiresApproval || bandSector?.Fee != 3.50m ||
    DeliverySettingsForWebsite.ValidBands([new(1, 2), new(1, 3)]) || DeliverySettingsForWebsite.ValidBands([new(4, 2)]) ||
    DeliverySettingsForWebsite.Decide(new DeliverySettings { RadiusMiles = 1, Fee = 2, RadiusBandsJson = "invalid" }, "NW1 9AA", 51.5434592, -0.1492259) != null)
    throw new Exception("Delivery radius bands failed.");
Console.WriteLine("Passed delivery radius bands, validation and sector interaction checks.");
if (!CommerceEndpoints.ValidPosEstimate(OrderType.Collection, null) || !CommerceEndpoints.ValidPosEstimate(OrderType.Collection, 10) ||
    !CommerceEndpoints.ValidPosEstimate(OrderType.Delivery, 30) || CommerceEndpoints.ValidPosEstimate(OrderType.Collection, 11) ||
    !CommerceEndpoints.ValidPosEstimate(OrderType.Delivery, 15) || CommerceEndpoints.ValidPosEstimate(OrderType.Delivery, 16) || CommerceEndpoints.ValidPosEstimate(OrderType.Collection, 0) ||
    CommerceEndpoints.ValidPosEstimate(OrderType.Delivery, 1450)) throw new Exception("POS estimate validation failed.");
Console.WriteLine("Passed POS estimated time validation checks.");
var days = Enumerable.Range(0, 7).Select(day => new OpeningDay(day, day is not (1 or 2), "09:00", "22:00")).ToList();
var hours = new OrderingSettings(true, days, false, null, [], null, []);
var mondayOpen = DateTimeOffset.Parse("2026-06-01T08:00:00Z");
var mondayClosed = DateTimeOffset.Parse("2026-06-01T21:00:00Z");
if (!OrderingAvailability.Valid(hours) || !OrderingAvailability.Evaluate(hours, mondayOpen).Accepting ||
    OrderingAvailability.Evaluate(hours, mondayClosed).NextOpenAt != DateTimeOffset.Parse("2026-06-02T08:00:00Z")) throw new Exception("London opening hours failed.");
var paused = hours with { Paused = true, PauseReasons = ["We are busy"], PauseUntil = mondayOpen.AddMinutes(30) };
if (OrderingAvailability.Evaluate(paused, mondayOpen).NextOpenAt != mondayOpen.AddMinutes(30) || OrderingAvailability.Evaluate(paused, mondayOpen).Reason != "We are busy") throw new Exception("Ordering pause failed.");
var holiday = hours with { Closures = [new ClosurePeriod(mondayOpen, mondayOpen.AddHours(2), ["Holiday"], null)] };
if (OrderingAvailability.Evaluate(holiday, mondayOpen).NextOpenAt != mondayOpen.AddHours(2)) throw new Exception("Scheduled closure failed.");
if (!OrderingAvailability.Evaluate(OrderingAvailability.Parse(null), mondayOpen).Accepting || OrderingAvailability.Evaluate(OrderingAvailability.Parse("invalid"), mondayOpen).Accepting) throw new Exception("Ordering settings fallback failed.");
var overnight = hours with { Hours = days.Select(d => d.Day == 1 ? d with { Open = "22:00", Close = "02:00" } : d with { Closed = true }).ToList() };
if (!OrderingAvailability.Evaluate(overnight, DateTimeOffset.Parse("2026-06-02T00:30:00Z")).Accepting || OrderingAvailability.Evaluate(overnight, DateTimeOffset.Parse("2026-06-02T01:00:00Z")).Accepting) throw new Exception("Overnight opening hours failed.");
Console.WriteLine("Passed ordering opening hours, pauses and scheduled closures checks.");
if (!StaffPushEndpoints.ValidEndpoint("https://web.push.apple.com/Qabcdef") ||
    !StaffPushEndpoints.ValidEndpoint("https://fcm.googleapis.com/fcm/send/test") ||
    StaffPushEndpoints.ValidEndpoint("http://web.push.apple.com/test") ||
    StaffPushEndpoints.ValidEndpoint("https://web.push.apple.com.evil.example/test") ||
    StaffPushEndpoints.ValidEndpoint("https://localhost/test") ||
    StaffPushEndpoints.ValidEndpoint("https://web.push.apple.com:8443/test") ||
    StaffPushEndpoints.ValidEndpoint("https://user@web.push.apple.com/test"))
    throw new Exception("Staff notification endpoint validation failed.");
Console.WriteLine("Passed staff push endpoint validation checks.");
if (StaffPushWorker.ReminderInterval(new ConfigurationBuilder().Build()) != TimeSpan.FromSeconds(30) ||
    StaffPushWorker.ReminderInterval(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["StaffPush:ReminderIntervalSeconds"] = "45" }).Build()) != TimeSpan.FromSeconds(45))
    throw new Exception("Staff push reminder interval configuration failed.");
Console.WriteLine("Passed staff push reminder interval configuration checks.");
var pushRoot = Path.Combine(Path.GetTempPath(), "anise-push-test-" + Guid.NewGuid().ToString("N"));
var pushEnvironment = new TestPushEnvironment { ContentRootPath = Path.Combine(pushRoot, "site") };
var pushProtection = new EphemeralDataProtectionProvider();
var pushKeys = new PushKeyStore(pushEnvironment, pushProtection).Get();
var reopenedKeys = new PushKeyStore(pushEnvironment, pushProtection).Get();
if (string.IsNullOrEmpty(pushKeys.PublicKey) || string.IsNullOrEmpty(pushKeys.PrivateKey) || pushKeys.PublicKey != reopenedKeys.PublicKey ||
    File.ReadAllText(Path.Combine(pushRoot, "data", "staff-push-keys.protected")).Contains(pushKeys.PrivateKey))
    throw new Exception("Staff push keys were not stored securely and persistently.");
Console.WriteLine("Passed protected staff push key persistence checks.");
using var subscriptionKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
var publicPoint = subscriptionKey.ExportParameters(false).Q;
static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
var clientKey = Base64Url(new byte[] { 4 }.Concat(publicPoint.X!).Concat(publicPoint.Y!).ToArray());
var pushHandler = new TestPushHandler();
using (var pushHttp = new HttpClient(pushHandler))
using (var pushClient = new WebPushClient(pushHttp))
{
    await pushClient.SendNotificationAsync(new PushSubscription("https://fcm.googleapis.com/fcm/send/test", clientKey, Base64Url(RandomNumberGenerator.GetBytes(16))),
        "{\"title\":\"New website order\"}", new Dictionary<string, object> { ["vapidDetails"] = pushKeys, ["TTL"] = 300 });
}
if (!pushHandler.WasSent) throw new Exception("Staff push message was not encrypted and sent.");
Console.WriteLine("Passed encrypted staff push message construction checks.");

var testSessionUnrefunded = "{\"id\":\"cs_test_123\",\"livemode\":false,\"payment_status\":\"paid\",\"currency\":\"gbp\",\"amount_total\":650,\"payment_intent\":{\"latest_charge\":{\"id\":\"ch_123\",\"currency\":\"gbp\",\"amount\":650,\"amount_refunded\":0,\"refunded\":false}}}";
var testSessionRefunded = testSessionUnrefunded.Replace("\"amount_refunded\":0,\"refunded\":false", "\"amount_refunded\":650,\"refunded\":true");
var noRefunds = "{\"has_more\":false,\"data\":[]}";
var doneRefunds = "{\"has_more\":false,\"data\":[{\"status\":\"succeeded\",\"currency\":\"gbp\",\"amount\":650}]}";
var pendingRefunds = doneRefunds.Replace("succeeded", "pending");
var paymentId = Guid.NewGuid();
var successfulHandler = new RefundHandler(testSessionUnrefunded, noRefunds, "{}", testSessionRefunded, doneRefunds);
var successfulResult = await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(successfulHandler), "sk_test_example", "cs_test_123", paymentId, 6.50m, CancellationToken.None);
if (successfulResult != WebsiteStripeRefund.Result.Complete || successfulHandler.PostCount != 1 || successfulHandler.IdempotencyKey != "website-decline-refund-" + paymentId.ToString("N")) throw new Exception("Automatic Stripe refund failed.");
var liveRefundHandler = new RefundHandler(testSessionUnrefunded.Replace("cs_test_", "cs_live_").Replace("\"livemode\":false", "\"livemode\":true"), noRefunds, "{}", testSessionRefunded.Replace("cs_test_", "cs_live_").Replace("\"livemode\":false", "\"livemode\":true"), doneRefunds);
if (await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(liveRefundHandler), "sk_live_example", "cs_live_123", paymentId, 6.50m, CancellationToken.None, true) != WebsiteStripeRefund.Result.Complete || liveRefundHandler.PostCount != 1)
    throw new Exception("Live website refund validation failed.");
var retryHandler = new RefundHandler(testSessionRefunded, doneRefunds);
if (await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(retryHandler), "sk_test_example", "cs_test_123", paymentId, 6.50m, CancellationToken.None) != WebsiteStripeRefund.Result.Complete || retryHandler.PostCount != 0) throw new Exception("Refund reconciliation repeated a refund.");
var pendingHandler = new RefundHandler(testSessionUnrefunded, pendingRefunds);
if (await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(pendingHandler), "sk_test_example", "cs_test_123", paymentId, 6.50m, CancellationToken.None) != WebsiteStripeRefund.Result.Pending || pendingHandler.PostCount != 0) throw new Exception("Pending refund was repeated.");
var failedHandler = new RefundHandler(testSessionUnrefunded, noRefunds);
if (await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(failedHandler), "sk_test_example", "cs_test_123", paymentId, 6.50m, CancellationToken.None) != WebsiteStripeRefund.Result.Unconfirmed || failedHandler.PostCount != 1) throw new Exception("Failed refund was not handled safely.");
var mismatchHandler = new RefundHandler(testSessionUnrefunded.Replace("\"amount_total\":650", "\"amount_total\":500"));
if (await WebsiteStripeRefund.EnsureRefundedAsync(new HttpClient(mismatchHandler), "sk_test_example", "cs_test_123", paymentId, 6.50m, CancellationToken.None) != WebsiteStripeRefund.Result.Unconfirmed || mismatchHandler.PostCount != 0) throw new Exception("Incorrect amount was refunded.");
Console.WriteLine("Passed automatic refund, retry, pending, failure and amount validation checks.");

var printerAddresses = new Dictionary<string, bool>
{
    ["192.168.1.233"] = true,
    ["10.0.0.50"] = true,
    ["255.255.255.255"] = false,
    ["192.168.1.999"] = false,
    [""] = false,
    ["http://192.168.1.233"] = false
};
foreach (var (address, expected) in printerAddresses)
    if (PrinterAddressValidation.Validate(address, out _) != expected)
        throw new Exception($"Printer address validation failed for '{address}'.");
Console.WriteLine("Passed receipt printer IPv4 validation checks.");

sealed class RefundHandler(params string[] responses) : HttpMessageHandler
{
    private readonly Queue<string> _responses = new(responses);
    public int PostCount { get; private set; }
    public string? IdempotencyKey { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post) { PostCount++; IdempotencyKey = request.Headers.GetValues("Idempotency-Key").Single(); }
        if (_responses.Count == 0) throw new HttpRequestException("Simulated connection failure");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(_responses.Dequeue()) });
    }
}

sealed class TestPushEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "test";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = "";
    public string EnvironmentName { get; set; } = "Test";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

sealed class TestPushHandler : HttpMessageHandler
{
    public bool WasSent { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        WasSent = request.Headers.Authorization is not null && body.Length > 0 && request.Headers.Contains("TTL");
        return new HttpResponseMessage(System.Net.HttpStatusCode.Created);
    }
}

sealed class CapturingStreetLogger : ILogger
{
    public List<StreetCandidateRejection> Reasons { get; } = [];
    public List<string> Messages { get; } = [];
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => new EmptyScope();
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Add(formatter(state, exception));
        if (state is IEnumerable<KeyValuePair<string, object?>> values &&
            values.FirstOrDefault(x => x.Key == "Reason").Value is StreetCandidateRejection reason)
            Reasons.Add(reason);
    }
    private sealed class EmptyScope : IDisposable { public void Dispose() { } }
}
