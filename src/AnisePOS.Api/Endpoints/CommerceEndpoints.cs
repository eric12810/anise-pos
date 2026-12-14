using AnisePOS.Api.Printing;
using AnisePOS.Api.Data;
using AnisePOS.Api.Domain;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;
using AnisePOS.Api.Diagnostics;

namespace AnisePOS.Api.Endpoints;

public static class CommerceEndpoints
{
    private static (string First, string? Last) CustomerNameParts(string name)
    {
        var split = name.LastIndexOf(' ', Math.Min(80, name.Length - 1));
        return split < 0 ? (name, null) : (name[..split].Trim(), name[(split + 1)..].Trim());
    }
    private static bool ValidOptionalCustomerName(string? name)
    {
        if (name is null) return true;
        if (name.Any(char.IsControl)) return false;
        name = name.Trim();
        if (name.Length == 0) return true;
        if (name.Length > 160) return false;
        var parts = CustomerNameParts(name);
        return parts.First.Length is >= 1 and <= 80 && (parts.Last?.Length ?? 0) <= 80;
    }
    public static bool ValidSavedCustomerAddress(string? name, string? phone, string? postcode, string? line1, string? line2) =>
        ValidOptionalCustomerName(name) &&
        !string.IsNullOrWhiteSpace(phone) && phone.Trim().Length <= 30 && TelephoneNumbers.Normalize(phone) is not null &&
        !string.IsNullOrWhiteSpace(postcode) && postcode.Trim().Length is >= 5 and <= 20 && !postcode.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(line1) && line1.Trim().Length <= 150 && !line1.Any(char.IsControl) &&
        (line2?.Trim().Length ?? 0) <= 150 && (line2 is null || !line2.Any(char.IsControl));
    public static bool ValidPosEstimate(OrderType type, int? minutes) => minutes is null ||
        (type is OrderType.Collection or OrderType.Delivery && minutes > 0 && minutes <= 1440 &&
         minutes % 5 == 0);
    private static async Task<Dictionary<(Guid CategoryId, Guid ProductId), int>> ProductPositions(AniseDbContext db)
    {
        var links = await db.Set<Dictionary<string, object>>("ProductCategories").AsNoTracking()
            .Select(link => new { CategoryId = EF.Property<Guid>(link, "CategoryId"), ProductId = EF.Property<Guid>(link, "ProductId"), Order = EF.Property<int?>(link, "DisplayOrder") }).ToListAsync();
        var defaults = await db.Products.AsNoTracking().Select(p => new { p.Id, p.DisplayOrder }).ToDictionaryAsync(p => p.Id, p => p.DisplayOrder);
        return links.ToDictionary(x => (x.CategoryId, x.ProductId), x => x.Order ?? defaults[x.ProductId]);
    }

    public static void MapMenuEndpoints(this IEndpointRouteBuilder app)
    {
        var menu = app.MapGroup("/api/menu");
        var menuManagement = app.MapGroup("/api/menu").RequireAuthorization("ManageMenu");

        menu.MapGet("", async (AniseDbContext db) =>
        {
            var categories = await db.Categories.AsNoTracking()
                .Include(category => category.Products).ThenInclude(product => product.Variants)
                .Include(category => category.Products).ThenInclude(product => product.ModifierGroups).ThenInclude(link => link.ModifierGroup).ThenInclude(group => group.Modifiers)
                .Where(category => category.IsAvailable).OrderBy(category => category.DisplayOrder).ThenBy(category => category.Name).ToListAsync();
            var positions = await ProductPositions(db);
            var imageIds = (await db.ProductImages.AsNoTracking().Select(i => i.ProductId).ToListAsync()).ToHashSet();
            return categories.Select(category => new MenuCategoryResponse(category.Id, category.Name, category.Slug,
                category.Products.Where(product => product.IsAvailable).OrderBy(product => positions.GetValueOrDefault((category.Id, product.Id), product.DisplayOrder)).ThenBy(product => product.Name)
                    .Select(product => new MenuProductResponse(product.Id, product.Name, product.Slug, product.Description, product.IsVegan, product.VeganSection, product.ChineseName, imageIds.Contains(product.Id) ? $"/api/menu/products/{product.Id}/image" : null,
                        product.Variants.Where(variant => variant.IsAvailable).OrderBy(variant => variant.DisplayOrder).ThenBy(variant => variant.Name)
                            .Select(variant => new MenuVariantResponse(variant.Id, variant.Name, variant.Sku, variant.Price)).ToList(),
                        product.ModifierGroups.OrderBy(link => link.DisplayOrder).Select(link => new MenuModifierGroupResponse(link.ModifierGroup.Id, link.ModifierGroup.Name,
                            link.ModifierGroup.MinimumSelections, link.ModifierGroup.MaximumSelections,
                            link.ModifierGroup.Modifiers.Where(modifier => modifier.IsAvailable).OrderBy(modifier => modifier.DisplayOrder).ThenBy(modifier => modifier.Name)
                                .Select(modifier => new MenuModifierResponse(modifier.Id, modifier.Name, modifier.PriceAdjustment)).ToList())).ToList())).ToList())).ToList();
        }).RequireCors("PublicWebsiteMenu");

        menu.MapGet("/products/{productId:guid}/image", async (Guid productId, AniseDbContext db) =>
        {
            var image = await db.ProductImages.AsNoTracking().SingleOrDefaultAsync(x => x.ProductId == productId);
            return image is null ? Results.NotFound() : Results.File(image.Data, image.ContentType);
        }).RequireCors("PublicWebsiteMenu");

        menuManagement.MapPost("/products/{productId:guid}/image", async (Guid productId, HttpRequest request, AniseDbContext db) =>
        {
            const int maxBytes = 5 * 1024 * 1024;
            if (request.ContentLength is > maxBytes) return Invalid("image", "Image must be 5 MB or smaller.");
            if (!await db.Products.AnyAsync(p => p.Id == productId)) return Results.NotFound();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await request.Body.ReadAsync(chunk)) > 0)
            {
                if (buffer.Length + read > maxBytes) return Invalid("image", "Image must be 5 MB or smaller.");
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            var type = bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ? "image/jpeg"
                : bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
                : bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? "image/webp" : null;
            if (type is null) return Invalid("image", "Choose a JPEG, PNG or WebP image.");
            var image = await db.ProductImages.FindAsync(productId);
            if (image is null) { image = new ProductImage { ProductId = productId }; db.ProductImages.Add(image); }
            image.Data = bytes; image.ContentType = type;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
        menuManagement.MapDelete("/products/{productId:guid}/image", async (Guid productId, AniseDbContext db) =>
        {
            var image = await db.ProductImages.FindAsync(productId);
            if (image is null) return Results.NotFound();
            db.ProductImages.Remove(image); await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPost("/categories", async (CreateCategoryRequest request, AniseDbContext db) =>
        {
            var slug = Slugify(request.Slug ?? request.Name);
            if (string.IsNullOrWhiteSpace(request.Name) || await db.Categories.AnyAsync(x => x.Slug == slug))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["A unique category name is required."] });
            var category = new Category { Name = request.Name.Trim(), Slug = slug, DisplayOrder = request.DisplayOrder };
            db.Categories.Add(category);
            await db.SaveChangesAsync();
            return Results.Created($"/api/menu/categories/{category.Id}", new { category.Id });
        });

        menuManagement.MapPost("/products", async (CreateProductRequest request, AniseDbContext db) =>
        {
            var slug = Slugify(request.Slug ?? request.Name);
            var categoryIds = request.CategoryIds ?? (request.CategoryId != Guid.Empty ? [request.CategoryId] : []);
            var categories = await db.Categories.Where(c => categoryIds.Contains(c.Id)).ToListAsync();
            if (string.IsNullOrWhiteSpace(request.Name) || request.Variants.Count == 0 || categoryIds.Count == 0 || categories.Count != categoryIds.Distinct().Count() || await db.Products.AnyAsync(x => x.Slug == slug))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["product"] = ["A unique name, valid category, and at least one variant are required."] });
            if (request.Variants.Any(x => string.IsNullOrWhiteSpace(x.Sku) || x.Price < 0) || request.Variants.Select(x => x.Sku).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Variants.Count)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["variants"] = ["Variants need distinct SKUs and non-negative prices."] });

            if (request.ChineseName?.Trim().Length > 150) return Invalid("chineseName", "Chinese name must be 150 characters or fewer.");
            var product = new Product { CategoryId = categories[0].Id, Categories = categories, ChineseName = string.IsNullOrWhiteSpace(request.ChineseName) ? null : request.ChineseName.Trim(), Name = request.Name.Trim(), Slug = slug, Description = request.Description?.Trim(), IsVegan = request.IsVegan, DisplayOrder = request.DisplayOrder };
            product.Variants = request.Variants.Select((variant, index) => new ProductVariant { Name = variant.Name.Trim(), Sku = variant.Sku.Trim(), Price = variant.Price, DisplayOrder = index }).ToList();
            db.Products.Add(product);
            await db.SaveChangesAsync();
            return Results.Created($"/api/menu/products/{product.Id}", new { product.Id });
        });

        menuManagement.MapPost("/modifier-groups", async (CreateModifierGroupRequest request, AniseDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || request.MinimumSelections < 0 || request.MaximumSelections < request.MinimumSelections || request.Modifiers.Count == 0 || request.Modifiers.Any(x => string.IsNullOrWhiteSpace(x.Name)))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["modifierGroup"] = ["A name, valid selection limits, and at least one modifier are required."] });
            var group = new ModifierGroup { Name = request.Name.Trim(), MinimumSelections = request.MinimumSelections, MaximumSelections = request.MaximumSelections };
            group.Modifiers = request.Modifiers.Select((modifier, index) => new Modifier { Name = modifier.Name.Trim(), PriceAdjustment = modifier.PriceAdjustment, DisplayOrder = index }).ToList();
            db.ModifierGroups.Add(group);
            await db.SaveChangesAsync();
            return Results.Created($"/api/menu/modifier-groups/{group.Id}", new { group.Id });
        });

        menuManagement.MapGet("/modifier-groups", async (AniseDbContext db) => await db.ModifierGroups.AsNoTracking().OrderBy(x => x.Name)
            .Select(group => new { group.Id, group.Name, group.MinimumSelections, group.MaximumSelections, Modifiers = group.Modifiers.OrderBy(x => x.DisplayOrder).Select(modifier => new { modifier.Id, modifier.Name, modifier.PriceAdjustment, modifier.IsAvailable }).ToList() }).ToListAsync());

        menuManagement.MapGet("/admin", async (AniseDbContext db) =>
        {
            var positions = await ProductPositions(db);
            var categories = await db.Categories.AsNoTracking().OrderBy(c => c.DisplayOrder).ThenBy(c => c.Name)
                .Select(c => new AdminCategoryResponse(c.Id, c.Name, c.IsAvailable,
                    c.Products.OrderBy(p => p.DisplayOrder).ThenBy(p => p.Name)
                        .Select(p => new AdminProductResponse(p.Id, p.Name, p.Description, p.IsAvailable, p.IsVegan, p.ChineseName, db.ProductImages.Any(i => i.ProductId == p.Id) ? "/api/menu/products/" + p.Id + "/image" : null,
                            p.Variants.OrderBy(v => v.DisplayOrder).ThenBy(v => v.Name)
                                .Select(v => new AdminVariantResponse(v.Id, v.Name, v.Sku, v.Price, v.IsAvailable)).ToList(),
                            p.ModifierGroups.OrderBy(link => link.DisplayOrder)
                                .Select(link => link.ModifierGroup.Name).ToList())).ToList())).ToListAsync();
            // Preserve the original product ordering for memberships that have not been reordered.
            foreach (var category in categories)
                category.Products.Sort((a, b) => {
                    var ao = positions[(category.Id, a.Id)];
                    var bo = positions[(category.Id, b.Id)];
                    var comparison = ao.CompareTo(bo);
                    return comparison != 0 ? comparison : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                });
            return categories;
        });

        menuManagement.MapPut("/categories/order", async (ReorderRequest request, AniseDbContext db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var categories = await db.Categories.ToListAsync();
            if (request.Ids is null || request.Ids.Count != categories.Count || request.Ids.Distinct().Count() != categories.Count || categories.Any(c => !request.Ids.Contains(c.Id)))
                return Results.Conflict(new { detail = "The categories changed. Refresh and try again." });
            var positions = request.Ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
            foreach (var category in categories) category.DisplayOrder = positions[category.Id];
            await db.SaveChangesAsync(); await transaction.CommitAsync(); return Results.NoContent();
        });
        menuManagement.MapPut("/categories/{categoryId:guid}/products/order", async (Guid categoryId, ReorderRequest request, AniseDbContext db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            if (!await db.Categories.AnyAsync(c => c.Id == categoryId)) return Results.NotFound();
            var links = await db.Set<Dictionary<string, object>>("ProductCategories")
                .Where(link => EF.Property<Guid>(link, "CategoryId") == categoryId).ToListAsync();
            if (request.Ids is null || request.Ids.Count != links.Count || request.Ids.Distinct().Count() != links.Count || links.Any(link => !request.Ids.Contains((Guid)link["ProductId"])))
                return Results.Conflict(new { detail = "The dishes in this category changed. Refresh and try again." });
            var positions = request.Ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
            foreach (var link in links) link["DisplayOrder"] = positions[(Guid)link["ProductId"]];
            await db.SaveChangesAsync(); await transaction.CommitAsync(); return Results.NoContent();
        });

        menuManagement.MapDelete("/categories/{categoryId:guid}", async (Guid categoryId, AniseDbContext db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var category = await db.Categories.Include(c => c.Products).SingleOrDefaultAsync(c => c.Id == categoryId);
            if (category is null) return Results.NotFound();
            if (category.Products.Count != 0 || await db.Products.AnyAsync(p => p.CategoryId == categoryId))
                return Results.Conflict(new { detail = "Move or remove every dish from this category before deleting it." });
            db.Categories.Remove(category);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Results.NoContent();
        });

        menuManagement.MapDelete("/products/{productId:guid}", async (Guid productId, AniseDbContext db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var product = await db.Products.Include(p => p.Categories).Include(p => p.Variants)
                .Include(p => p.ModifierGroups).SingleOrDefaultAsync(p => p.Id == productId);
            if (product is null) return Results.NotFound();
            // Order lines keep their own names and prices; clear references before removing catalog records.
            var variantIds = product.Variants.Select(v => v.Id).ToList();
            await db.OrderLines.Where(l => l.ProductId == productId || (l.ProductVariantId.HasValue && variantIds.Contains(l.ProductVariantId.Value)))
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ProductId, (Guid?)null).SetProperty(l => l.ProductVariantId, (Guid?)null));
            product.Categories.Clear();
            db.ProductModifierGroups.RemoveRange(product.ModifierGroups);
            db.ProductVariants.RemoveRange(product.Variants);
            db.Products.Remove(product);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Results.NoContent();
        });

        menuManagement.MapPut("/categories/{categoryId:guid}", async (Guid categoryId, UpdateCategoryRequest request, AniseDbContext db) =>
        {
            var category = await db.Categories.FindAsync(categoryId);
            if (category is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name)) return Invalid("name", "A category name is required.");
            category.Name = request.Name.Trim(); category.IsAvailable = request.IsAvailable; category.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPut("/products/{productId:guid}", async (Guid productId, UpdateProductRequest request, AniseDbContext db) =>
        {
            var product = await db.Products.Include(p => p.Categories).SingleOrDefaultAsync(p => p.Id == productId);
            if (product is null) return Results.NotFound();
            var categoryIds = request.CategoryIds ?? (request.CategoryId != Guid.Empty ? [request.CategoryId] : []);
            var categories = await db.Categories.Where(c => categoryIds.Contains(c.Id)).ToListAsync();
            if (string.IsNullOrWhiteSpace(request.Name) || categoryIds.Count == 0 || categories.Count != categoryIds.Distinct().Count())
                return Invalid("product", "A product name and at least one valid category are required.");
            if (request.ChineseName.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)) return Invalid("chineseName", "Chinese name must be text.");
            var chineseName = request.ChineseName.ValueKind == JsonValueKind.String ? request.ChineseName.GetString()?.Trim() : null;
            if (chineseName?.Length > 150) return Invalid("chineseName", "Chinese name must be 150 characters or fewer.");
            if (request.ChineseName.ValueKind != JsonValueKind.Undefined) product.ChineseName = string.IsNullOrWhiteSpace(chineseName) ? null : chineseName;
            product.Categories.Clear(); foreach (var category in categories) product.Categories.Add(category);
            product.CategoryId = categories[0].Id; product.Name = request.Name.Trim(); product.Description = request.Description?.Trim();
            product.IsAvailable = request.IsAvailable; product.IsVegan = request.IsVegan ?? product.IsVegan; product.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPost("/products/{productId:guid}/variants", async (Guid productId, CreateVariantRequest request, AniseDbContext db) =>
        {
            if (!await db.Products.AnyAsync(p => p.Id == productId)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Sku) || request.Price < 0 || await db.ProductVariants.AnyAsync(v => v.Sku == request.Sku.Trim()))
                return Invalid("variant", "A name, unique SKU, and non-negative price are required.");
            var displayOrder = await db.ProductVariants.Where(v => v.ProductId == productId).CountAsync();
            var variant = new ProductVariant { ProductId = productId, Name = request.Name.Trim(), Sku = request.Sku.Trim(), Price = request.Price, DisplayOrder = displayOrder };
            db.ProductVariants.Add(variant); await db.SaveChangesAsync(); return Results.Created($"/api/menu/variants/{variant.Id}", new { variant.Id });
        });

        menuManagement.MapPut("/variants/{variantId:guid}", async (Guid variantId, UpdateVariantRequest request, AniseDbContext db) =>
        {
            var variant = await db.ProductVariants.FindAsync(variantId);
            if (variant is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name) || request.Price < 0) return Invalid("variant", "A name and non-negative price are required.");
            variant.Name = request.Name.Trim(); variant.Price = request.Price; variant.IsAvailable = request.IsAvailable; variant.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPut("/modifier-groups/{groupId:guid}", async (Guid groupId, UpdateModifierGroupRequest request, AniseDbContext db) =>
        {
            var group = await db.ModifierGroups.FindAsync(groupId);
            if (group is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name) || request.MinimumSelections < 0 || request.MaximumSelections < request.MinimumSelections)
                return Invalid("modifierGroup", "A name and valid choice limits are required.");
            group.Name = request.Name.Trim(); group.MinimumSelections = request.MinimumSelections; group.MaximumSelections = request.MaximumSelections; group.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPost("/modifier-groups/{groupId:guid}/modifiers", async (Guid groupId, CreateModifierRequest request, AniseDbContext db) =>
        {
            if (!await db.ModifierGroups.AnyAsync(g => g.Id == groupId)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name)) return Invalid("modifier", "A choice name is required.");
            var displayOrder = await db.Modifiers.Where(m => m.ModifierGroupId == groupId).CountAsync();
            var modifier = new Modifier { ModifierGroupId = groupId, Name = request.Name.Trim(), PriceAdjustment = request.PriceAdjustment, DisplayOrder = displayOrder };
            db.Modifiers.Add(modifier); await db.SaveChangesAsync(); return Results.Created($"/api/menu/modifiers/{modifier.Id}", new { modifier.Id });
        });

        menuManagement.MapPut("/modifiers/{modifierId:guid}", async (Guid modifierId, UpdateModifierRequest request, AniseDbContext db) =>
        {
            var modifier = await db.Modifiers.FindAsync(modifierId);
            if (modifier is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Name)) return Invalid("modifier", "A choice name is required.");
            modifier.Name = request.Name.Trim(); modifier.PriceAdjustment = request.PriceAdjustment; modifier.IsAvailable = request.IsAvailable; modifier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(); return Results.NoContent();
        });

        menuManagement.MapPost("/import", async (MenuImportRequest request, AniseDbContext db) =>
        {
            var addedCategories = 0; var addedProducts = 0; var updatedProducts = 0;
            foreach (var sourceCategory in request.Categories)
            {
                var categorySlug = Slugify(sourceCategory.Name);
                var category = db.Categories.Local.FirstOrDefault(x => x.Slug == categorySlug) ?? await db.Categories.SingleOrDefaultAsync(x => x.Slug == categorySlug);
                if (category is null) { category = new Category { Name = sourceCategory.Name.Trim(), Slug = categorySlug, DisplayOrder = addedCategories++ }; db.Categories.Add(category); }
                foreach (var sourceProduct in sourceCategory.Products)
                {
                    var slug = Slugify(sourceProduct.Name);
                    var product = db.Products.Local.FirstOrDefault(x => x.Slug == slug) ?? await db.Products.Include(x => x.Variants).Include(x => x.Categories).SingleOrDefaultAsync(x => x.Slug == slug);
                    if (product is null)
                    {
                        product = new Product { CategoryId = category.Id, Categories = new List<Category> { category }, Name = sourceProduct.Name.Trim(), Slug = slug, Description = sourceProduct.Description?.Trim(), DisplayOrder = addedProducts };
                        product.Variants.Add(new ProductVariant { Name = "Regular", Sku = $"FB-{slug}"[..Math.Min(80, $"FB-{slug}".Length)], Price = sourceProduct.Price });
                        db.Products.Add(product); addedProducts++;
                    }
                    else { if (!product.Categories.Any(c => c.Id == category.Id)) product.Categories.Add(category); product.Description = sourceProduct.Description?.Trim(); product.Variants.First().Price = sourceProduct.Price; product.UpdatedAtUtc = DateTimeOffset.UtcNow; updatedProducts++; }
                }
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { addedCategories, addedProducts, updatedProducts });
        });

        menuManagement.MapPut("/products/{productId:guid}/modifier-groups/{groupId:guid}", async (Guid productId, Guid groupId, AniseDbContext db) =>
        {
            if (!await db.Products.AnyAsync(x => x.Id == productId) || !await db.ModifierGroups.AnyAsync(x => x.Id == groupId)) return Results.NotFound();
            if (!await db.ProductModifierGroups.AnyAsync(x => x.ProductId == productId && x.ModifierGroupId == groupId))
            {
                db.ProductModifierGroups.Add(new ProductModifierGroup { ProductId = productId, ModifierGroupId = groupId });
                await db.SaveChangesAsync();
            }
            return Results.NoContent();
        });
    }

    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/api/orders").RequireAuthorization();

        orders.MapGet("/history", async (string? query, OrderStatus? status, OrderType? orderType,
            DateTimeOffset? from, DateTimeOffset? to, int page, int pageSize, AniseDbContext db) =>
        {
            page = Math.Max(page, 1);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var ordersQuery = db.Orders.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(query))
            {
                var term = query.Trim();
                if (long.TryParse(term.TrimStart('#'), out var orderNumber))
                    ordersQuery = ordersQuery.Where(o => o.OrderNumber == orderNumber ||
                        (o.CustomerPhone != null && o.CustomerPhone.Contains(term)));
                else
                    ordersQuery = ordersQuery.Where(o =>
                        (o.CustomerName != null && o.CustomerName.Contains(term)) ||
                        (o.CustomerPhone != null && o.CustomerPhone.Contains(term)) ||
                        (o.DeliveryAddress != null && o.DeliveryAddress.Contains(term)));
            }
            if (status.HasValue) ordersQuery = ordersQuery.Where(o => o.Status == status.Value);
            if (orderType.HasValue) ordersQuery = ordersQuery.Where(o => o.OrderType == orderType.Value);
            if (from.HasValue) ordersQuery = ordersQuery.Where(o => o.CreatedAtUtc >= from.Value);
            if (to.HasValue) ordersQuery = ordersQuery.Where(o => o.CreatedAtUtc < to.Value);

            var totalCount = await ordersQuery.CountAsync();
            var items = await ordersQuery.OrderByDescending(o => o.CreatedAtUtc).ThenByDescending(o => o.Id)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(o => new OrderHistoryItemResponse(o.OrderNumber,
                    o.Payments.Any(p => p.Provider == "WebsiteCash" || p.Provider == "StripeCheckout") ? "WEB" : "POS",
                    o.CreatedAtUtc, o.OrderType, o.Status,
                    o.CustomerName, o.CustomerPhone, o.Total, o.Lines.Sum(l => l.Quantity),
                    o.Payments.OrderByDescending(p => p.CreatedAtUtc)
                        .Select(p => new ReceiptPaymentResponse(p.Method, p.Status)).FirstOrDefault(),
                    o.Refunds.Where(r => r.Status == RefundStatus.Completed).Sum(r => r.Amount),
                    o.Payments.Where(p => p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.PartiallyRefunded || p.Status == PaymentStatus.Refunded).Sum(p => p.Amount)
                        > o.Refunds.Where(r => r.Status == RefundStatus.Completed || r.Status == RefundStatus.Pending).Sum(r => r.Amount),
                    !o.Refunds.Any(r => r.Status == RefundStatus.Pending)))
                .ToListAsync();
            return Results.Ok(new OrderHistoryResponse(items, page, pageSize, totalCount));
        });

        orders.MapPost("", async (CreateOrderRequest request, AniseDbContext db, ClaimsPrincipal staff,
            IServiceScopeFactory scopes, IConfiguration config, ILoggerFactory loggerFactory) =>
        {
            if (request.Lines.Count == 0 || request.Lines.Any(line => line.Quantity < 1))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["lines"] = ["An order needs at least one line with a positive quantity."] });
            if (request.PaymentMethod is not (PaymentMethod.Cash or PaymentMethod.Card or PaymentMethod.SumUp or PaymentMethod.Stripe))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["paymentMethod"] = ["Choose Cash, SumUp, Card or Stripe."] });
            if (!ValidPosEstimate(request.OrderType, request.EstimatedMinutes))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["estimatedMinutes"] = ["Choose a valid estimate in 5-minute increments."] });
            if (request.OrderType != OrderType.Delivery && request.CustomerAddressId.HasValue)
                return Invalid("customerAddressId", "Collection orders cannot select a delivery address.");
            if (request.CustomerAddressId.HasValue && !request.CustomerId.HasValue)
                return Invalid("customerAddressId", "Select a customer for this address.");
            if (request.DeliveryInstructions?.Length > 500)
                return Invalid("deliveryInstructions", "Delivery instructions must be 500 characters or fewer.");

            var variantIds = request.Lines.Select(line => line.VariantId).Distinct().ToList();
            var variants = await db.ProductVariants.Include(variant => variant.Product).ThenInclude(product => product.ModifierGroups).ThenInclude(link => link.ModifierGroup).ThenInclude(group => group.Modifiers)
                .Where(variant => variantIds.Contains(variant.Id) && variant.IsAvailable && variant.Product.IsAvailable && variant.Product.Categories.Any(category => category.IsAvailable)).ToDictionaryAsync(variant => variant.Id);
            if (variants.Count != variantIds.Count) return Results.ValidationProblem(new Dictionary<string, string[]> { ["lines"] = ["One or more selected variants are unavailable."] });

            var order = new Order { OrderType = request.OrderType, CustomerName = request.CustomerName?.Trim(), CustomerPhone = request.CustomerPhone?.Trim(), Notes = request.Notes?.Trim(), DeliveryAddress = request.DeliveryAddress?.Trim(),
                AddressProvenance = request.OrderType == OrderType.Delivery ? request.CustomerAddressId.HasValue ? AddressProvenance.SavedAddress : AddressProvenance.ForPos(request.AddressProvenance) : null };
            if (request.EstimatedMinutes is int estimate) order.EstimatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(estimate);
            foreach (var requestLine in request.Lines)
            {
                var variant = variants[requestLine.VariantId];
                var permittedGroups = variant.Product.ModifierGroups.ToDictionary(link => link.ModifierGroupId, link => link.ModifierGroup);
                var selectedModifiers = requestLine.ModifierIds.Distinct().ToList();
                var modifiers = permittedGroups.Values.SelectMany(group => group.Modifiers).Where(modifier => selectedModifiers.Contains(modifier.Id) && modifier.IsAvailable).ToList();
                if (modifiers.Count != selectedModifiers.Count || modifiers.Any(modifier => !permittedGroups.ContainsKey(modifier.ModifierGroupId)))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["modifiers"] = ["One or more modifiers are unavailable or do not belong to this product."] });
                if (permittedGroups.Values.Any(group => { var count = modifiers.Count(modifier => modifier.ModifierGroupId == group.Id); return count < group.MinimumSelections || count > group.MaximumSelections; }))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["modifiers"] = ["Modifier selections do not meet the product's requirements."] });

                var modifierTotal = modifiers.Sum(modifier => modifier.PriceAdjustment);
                var line = new OrderLine { ProductId = variant.ProductId, ProductVariantId = variant.Id, ProductName = variant.Product.Name, VariantName = variant.Name, UnitPrice = variant.Price, Quantity = requestLine.Quantity, LineTotal = (variant.Price + modifierTotal) * requestLine.Quantity, Notes = requestLine.Notes?.Trim() };
                line.Modifiers = modifiers.Select(modifier => new OrderLineModifier { ModifierId = modifier.Id, ModifierName = modifier.Name, PriceAdjustment = modifier.PriceAdjustment }).ToList();
                order.Lines.Add(line);
            }
            order.Subtotal = order.Lines.Sum(line => line.LineTotal);
            order.DeliveryFee = request.DeliveryFee < 0 ? 0 : request.DeliveryFee;
            order.CustomFee = request.CustomFee < 0 ? 0 : request.CustomFee;
            order.CustomFeeDescription = order.CustomFee > 0
                ? string.IsNullOrWhiteSpace(request.CustomFeeDescription) ? "Additional charge" : request.CustomFeeDescription.Trim()
                : null;
            order.Total = order.Subtotal + order.DeliveryFee + order.CustomFee;
            order.Payments.Add(new Payment { Method = request.PaymentMethod, Status = PaymentStatus.Pending, Amount = order.Total });
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            if (request.CustomerAddressId is Guid addressId)
            {
                if (!CustomerManagement.TryParseAddress(order.DeliveryAddress, out var submitted))
                    return Invalid("deliveryAddress", "The selected saved address does not match the delivery address.");
                var selected = await db.CustomerAddresses.AsNoTracking().SingleOrDefaultAsync(a => a.Id == addressId && !a.IsArchived && !a.Customer.IsArchived);
                if (selected is null || selected.CustomerId != request.CustomerId ||
                    AddressKeys.Create(selected.Line1, selected.Line2, selected.City, selected.Postcode) != AddressKeys.Create(submitted.Line1, submitted.Line2, "", submitted.Postcode))
                    return Invalid("customerAddressId", "The selected saved address is unavailable or does not match this customer and delivery address.");
            }
            var association = await new CustomerManagement(db).AssociateAsync(order.CustomerPhone, order.CustomerName,
                order.DeliveryAddress, order.OrderType == OrderType.Delivery, true, request.CustomerId,
                addressProvenance: AddressProvenance.ForPos(request.AddressProvenance));
            if (request.CustomerId.HasValue && association.Customer?.Id != request.CustomerId)
                return Invalid("customerId", "The selected customer is unavailable or does not match this telephone number.");
            if (association.Customer is not null)
            {
                order.Customer = association.Customer;
                if (association.Address is not null)
                {
                    order.CustomerAddress = association.Address;
                    order.AddressProvenance = AddressProvenance.ForPosOrder(request.AddressProvenance,
                        association.Address.AddressProvenance, db.Entry(association.Address).State != EntityState.Added);
                    order.DeliveryInstructions = request.DeliveryInstructions?.Trim() ?? association.Address.DeliveryInstructions;
                    if (db.Entry(association.Address).State == EntityState.Added)
                        association.Address.DeliveryInstructions = request.DeliveryInstructions?.Trim();
                }
            }
            if (order.OrderType == OrderType.Delivery && association.Address is null)
                order.DeliveryInstructions = request.DeliveryInstructions?.Trim();
            var startPreparing = !await db.Orders.AnyAsync(o => o.Status == OrderStatus.Preparing);
            if (startPreparing) order.Status = OrderStatus.Preparing;
            order.StatusHistory.Add(new OrderStatusHistory { Status = OrderStatus.Draft,
                Note = string.IsNullOrWhiteSpace(request.Source) ? "Order created" : $"Order created via {request.Source.Trim()}",
                ChangedBy = staff.FindFirstValue(ClaimTypes.NameIdentifier) });
            if (startPreparing)
                order.StatusHistory.Add(new OrderStatusHistory { Status = OrderStatus.Preparing,
                    Note = "Started preparing because the preparation queue was empty",
                    ChangedBy = staff.FindFirstValue(ClaimTypes.NameIdentifier) });
            db.Orders.Add(order);
            if (!await OrderNumbers.SaveNewOrderAsync(db, order)) return Results.Problem("Could not allocate an order number. Please try again.", statusCode: 503);
            await tx.CommitAsync();
            await PostcodeDirectory.LearnAfterOrderAsync(scopes, order.DeliveryAddress, order.AddressProvenance,
                config, loggerFactory.CreateLogger("PostcodeDirectory"));
            await PostcodeDirectory.LearnIndependentBeforeGoogleAsync(scopes, order.DeliveryAddress,
                request.IndependentAddressBeforeGoogle, order.AddressProvenance,
                config, loggerFactory.CreateLogger("PostcodeDirectory"));
            return Results.Created($"/api/orders/{order.OrderNumber}", new CreateOrderResponse(order.OrderNumber, order.Status, order.Total));
        });

        orders.MapPost("/customer-address", async (SaveCustomerAddressRequest request, AniseDbContext db,
            IServiceScopeFactory scopes, IConfiguration config, ILoggerFactory loggerFactory) =>
        {
            if (!ValidSavedCustomerAddress(request.Name, request.Phone, request.Postcode, request.AddressLine1, request.AddressLine2))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["customerAddress"] = ["Enter a valid phone number, postcode and address line 1. Check field lengths."] });
            var addressText = string.Join("\n", new[] { request.Postcode, request.AddressLine1, request.AddressLine2 }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            if (!CustomerManagement.TryParseAddress(addressText, out _))
                return Invalid("customerAddress", "Enter a complete UK postcode and address.");
            await using var addressTx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var result = await new CustomerManagement(db).AssociateAsync(request.Phone, request.Name, addressText, true, false,
                request.CustomerId, addressProvenance: AddressProvenance.ForPos(request.AddressProvenance));
            if (request.CustomerId.HasValue && result.Customer?.Id != request.CustomerId)
                return Invalid("customerId", "The selected customer does not match this telephone number.");
            if (result.Match == CustomerMatch.Ambiguous)
                return Results.Conflict(new { message = "More than one customer has this phone number. Select a customer before saving an address." });
            if (result.Customer is null || result.Address is null)
                return Invalid("customerAddress", "Enter a valid phone number and address.");
            if (request.DeliveryInstructions?.Length > 500)
                return Invalid("deliveryInstructions", "Delivery instructions must be 500 characters or fewer.");
            if (db.Entry(result.Address).State == EntityState.Added)
                result.Address.DeliveryInstructions = request.DeliveryInstructions?.Trim();
            await db.SaveChangesAsync();
            await addressTx.CommitAsync();
            var provenance = AddressProvenance.ForStored(result.Address.AddressProvenance);
            var learning = await PostcodeDirectory.LearnAfterSaveAsync(scopes, addressText, provenance, config,
                loggerFactory.CreateLogger("PostcodeDirectory"));
            var independentLearning = await PostcodeDirectory.LearnIndependentBeforeGoogleAsync(scopes, addressText,
                request.IndependentAddressBeforeGoogle, provenance, config,
                loggerFactory.CreateLogger("PostcodeDirectory"));
            return Results.Ok(new { message = "Customer address saved.", customerId = result.Customer.Id,
                addressId = result.Address.Id, addressProvenance = provenance,
                streetLearned = learning is DirectoryLearningResult.Inserted or DirectoryLearningResult.Existing ||
                    independentLearning is DirectoryLearningResult.Inserted or DirectoryLearningResult.Existing });
        });

        orders.MapGet("/address-by-phone", async (string phone, Guid? customerId, AniseDbContext db) =>
        {
            var normalizedPhone = TelephoneNumbers.Normalize(phone);
            if (normalizedPhone is null) return Results.NotFound();
            var lookupSuffix = normalizedPhone[^7..];
            var compactPhone = new string(phone.Where(char.IsAsciiDigit).ToArray());
            var candidates = await db.Customers.AsNoTracking().Include(c => c.Addresses)
                .Where(c => !c.IsArchived && (c.NormalizedPhone == normalizedPhone ||
                    (c.NormalizedPhone == null && c.Phone != null && c.Phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(lookupSuffix))))
                .OrderByDescending(c => c.UpdatedAtUtc ?? c.CreatedAtUtc).ToListAsync();
            var matchingCustomers = candidates.Where(c => c.NormalizedPhone == normalizedPhone || TelephoneNumbers.Normalize(c.Phone) == normalizedPhone).ToList();
            if (customerId.HasValue && matchingCustomers.All(c => c.Id != customerId.Value)) return Results.NotFound();
            if (matchingCustomers.Count > 1 && !customerId.HasValue) return Results.Ok(new { ambiguous = true, customers = matchingCustomers.Select(c => new { customerId = c.Id, customerName = string.Join(" ", new[] { c.FirstName, c.LastName }.Where(part => !string.IsNullOrWhiteSpace(part))), phone = c.Phone }) });
            var customer = customerId.HasValue ? matchingCustomers.Single(c => c.Id == customerId.Value) : matchingCustomers.SingleOrDefault();
            var savedAddress = customer?.Addresses.Where(a => !a.IsArchived && !string.IsNullOrWhiteSpace(a.Line1) && !string.IsNullOrWhiteSpace(a.Postcode))
                .OrderByDescending(a => a.LastUsedAtUtc).ThenByDescending(a => a.IsDefault).ThenByDescending(a => a.CreatedAtUtc).FirstOrDefault();
            if (savedAddress is not null)
                return Results.Ok(new { customerName = string.Join(" ", new[] { customer!.FirstName, customer.LastName }.Where(part => !string.IsNullOrWhiteSpace(part))),
                    customerId = customer.Id, phone = customer.Phone,
                    addresses = customer.Addresses.Where(a => !a.IsArchived && !string.IsNullOrWhiteSpace(a.Line1) && !string.IsNullOrWhiteSpace(a.Postcode))
                        .OrderByDescending(a => a.LastUsedAtUtc).ThenByDescending(a => a.IsDefault).ThenByDescending(a => a.CreatedAtUtc)
                        .Select(a => new { addressId = a.Id, a.Label, a.Line1, a.Line2, a.City, a.Postcode,
                            a.AddressProvenance, a.DeliveryInstructions, a.IsDefault, a.LastUsedAtUtc }),
                    deliveryAddress = string.Join("\n", new[] { savedAddress.Postcode, savedAddress.Line1, savedAddress.Line2 }.Where(part => !string.IsNullOrWhiteSpace(part))) });
            if (customer is not null)
                return Results.Ok(new { customerId = customer.Id, customerName = string.Join(" ", new[] { customer.FirstName, customer.LastName }.Where(part => !string.IsNullOrWhiteSpace(part))), phone = customer.Phone, addresses = Array.Empty<object>() });
            var archivedCandidates = await db.Customers.AsNoTracking().Where(c => c.IsArchived &&
                (c.NormalizedPhone == normalizedPhone || (c.NormalizedPhone == null && c.Phone != null &&
                    c.Phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(lookupSuffix))))
                .Select(c => new { c.Phone, c.NormalizedPhone }).ToListAsync();
            if (archivedCandidates.Any(c => c.NormalizedPhone == normalizedPhone || TelephoneNumbers.Normalize(c.Phone) == normalizedPhone))
                return Results.NotFound();
            var historical = await db.Orders.AsNoTracking()
                .Where(o => o.CustomerId == null && o.OrderType == OrderType.Delivery && o.CustomerPhone != null && o.DeliveryAddress != null && o.DeliveryAddress != ""
                    && (o.CustomerPhone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "") == compactPhone ||
                        o.CustomerPhone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "").EndsWith(lookupSuffix)))
                .OrderByDescending(o => o.CreatedAtUtc)
                .Select(o => new { o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.CustomerId })
                .ToListAsync();
            var matches = historical.Where(o => TelephoneNumbers.Normalize(o.CustomerPhone) == normalizedPhone &&
                (customer is null || o.CustomerId is null || o.CustomerId == customer.Id)).ToList();
            if (matches.Count == 0 || matches.Select(o => o.CustomerName?.Trim().ToUpperInvariant()).Distinct().Take(2).Count() > 1)
                return Results.NotFound();
            return Results.Ok(new { matches[0].CustomerName, matches[0].DeliveryAddress });
        });

        orders.MapGet("/google-maps-config", (IConfiguration configuration) =>
            Results.Ok(new { browserKey = configuration["GoogleMaps:BrowserKey"], configured = !string.IsNullOrWhiteSpace(configuration["GoogleMaps:BrowserKey"]) }));

        orders.MapPost("/driving-route", async (DrivingRouteRequest request, IConfiguration configuration,
            IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory, GoogleRouteDiagnosticState routeState, CancellationToken ct) =>
        {
            var key = configuration["GoogleMaps:RoutesServerKey"];
            var destination = string.IsNullOrWhiteSpace(request.Address) ? request.Postcode?.Trim() : request.Address.Trim();
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(destination))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["destination"] = ["Enter a complete postcode or address."] });
            using var message = new HttpRequestMessage(HttpMethod.Post, "https://routes.googleapis.com/directions/v2:computeRoutes");
            message.Headers.TryAddWithoutValidation("X-Goog-Api-Key", key);
            message.Headers.TryAddWithoutValidation("X-Goog-FieldMask", "routes.distanceMeters,routes.duration,routes.polyline.encodedPolyline,routes.legs.startLocation,routes.legs.endLocation");
            object destinationValue = request.PlaceId is { Length: > 0 } ? new { placeId = request.PlaceId } : new { address = destination };
            message.Content = new StringContent(JsonSerializer.Serialize(new {
                origin = new { address = "Anise, NW1 8ET, London, UK" },
                destination = destinationValue,
                travelMode = "DRIVE", routingPreference = "TRAFFIC_UNAWARE", languageCode = "en-GB", regionCode = "GB"
            }), System.Text.Encoding.UTF8, "application/json");
            try
            {
                var client = httpClientFactory.CreateClient(); client.Timeout = TimeSpan.FromSeconds(12);
                using var response = await client.SendAsync(message, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    var error = ParseGoogleRouteError(body);
                    var category = ClassifyGoogleRouteError((int)response.StatusCode, error.Status);
                    var ipMentioned = error.Message is not null &&
                        System.Text.RegularExpressions.Regex.IsMatch(error.Message, "\\b(?:IP|IPv4|source address|client address)\\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var safeMessage = SanitizeGoogleRouteMessage(error.Message, destination, request.PlaceId);
                    loggerFactory.CreateLogger("AnisePOS.GoogleRoutes").LogWarning(
                        "Google Routes failed. HttpStatus={HttpStatus} GoogleStatus={GoogleStatus} Category={Category} SanitisedMessage={Message} MentionsOutboundIp={MentionsOutboundIp}",
                        (int)response.StatusCode, error.Status ?? "unknown", category, safeMessage, ipMentioned);
                    routeState.Record(new GoogleRouteDiagnosticSnapshot(DateTimeOffset.UtcNow, (int)response.StatusCode,
                        error.Status ?? "unknown", category, safeMessage, ipMentioned));
                    return Results.Problem(SafeGoogleRouteError(category, ipMentioned), statusCode: GoogleRouteHttpStatus(category));
                }
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var route = json.RootElement.GetProperty("routes").EnumerateArray().FirstOrDefault();
                if (route.ValueKind == JsonValueKind.Undefined || !route.TryGetProperty("distanceMeters", out var metres))
                    return Results.Problem("No driving route was found. Confirm the address or enter a manual delivery charge.", statusCode: StatusCodes.Status422UnprocessableEntity);
                var distance = metres.GetInt64();
                var duration = route.GetProperty("duration").GetString() ?? "0s";
                var seconds = double.TryParse(duration.TrimEnd('s'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                var polyline = route.GetProperty("polyline").GetProperty("encodedPolyline").GetString();
                return Results.Ok(new DrivingRouteResponse(distance, Math.Round(distance / 1609.344, 2), (int)Math.Round(seconds / 60), distance > 2 * 1609.344 ? 2.50m : 0m, polyline));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Problem("The driving route timed out.", statusCode: 504); }
            catch (HttpRequestException) { return Results.Problem("Google route service is unavailable. Enter a manual delivery charge.", statusCode: 502); }
        });

        orders.MapPost("/{orderNumber:long}/print/{type}", async (long orderNumber, string type,
            AniseDbContext db, ReceiptPrinter printer, ILogger<ReceiptPrinter> logger, CancellationToken ct) =>
        {
            if (type is not ("customer" or "kitchen")) return Results.BadRequest(new { message = "Invalid receipt type." });
            var order = await db.Orders.AsNoTracking().Include(o => o.Payments)
                .Include(o => o.Lines).ThenInclude(l => l.Modifiers)
                .SingleOrDefaultAsync(o => o.OrderNumber == orderNumber, ct);
            if (order is null) return Results.NotFound();
            var veganProductIds = await db.Products.AsNoTracking()
                .Where(p => p.IsVegan && order.Lines.Where(l => l.ProductId.HasValue).Select(l => l.ProductId!.Value).Contains(p.Id))
                .Select(p => p.Id).ToListAsync(ct);
            foreach (var line in order.Lines) line.IsVegan = line.ProductId.HasValue && veganProductIds.Contains(line.ProductId.Value);
            try
            {
                var printerHost = await db.DeliverySettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.PrinterIpAddress).SingleOrDefaultAsync(ct);
                await printer.PrintAsync(order, type == "kitchen", ct, printerHost);
                return Results.Ok(new { message = "Sent to printer. Check the printer for the receipt." });
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not send order {OrderNumber} to receipt printer", orderNumber);
                return Results.Problem("Could not send to the printer. Check that the POS server can reach it. If printing started, check the printer before retrying.", statusCode: 503);
            }
        });

        orders.MapGet("/{orderNumber:long}/receipt", async (long orderNumber, AniseDbContext db) =>
        {
            var receipt = await db.Orders.AsNoTracking().Where(o => o.OrderNumber == orderNumber)
                .Select(o => new ReceiptResponse(o.OrderNumber, o.OrderType, o.Status, o.CreatedAtUtc,
                    o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.Notes, o.EstimatedAtUtc, o.Subtotal,
                    o.DiscountTotal, o.DeliveryFee, o.CustomFeeDescription, o.CustomFee, o.Total,
                    o.Payments.OrderByDescending(p => p.CreatedAtUtc)
                        .Select(p => new ReceiptPaymentResponse(p.Method, p.Status)).FirstOrDefault(),
                    o.Lines.OrderBy(l => l.CreatedAtUtc).ThenBy(l => l.Id)
                        .Select(l => new ReceiptLineResponse(l.ProductName, db.Products.Where(p => p.Id == l.ProductId).Select(p => p.ChineseName).FirstOrDefault(), db.Products.Where(p => p.Id == l.ProductId).Select(p => p.IsVegan).FirstOrDefault(), l.VariantName, l.Quantity,
                            l.UnitPrice, l.LineTotal, l.Notes, l.Modifiers.OrderBy(m => m.CreatedAtUtc)
                                .Select(m => new ReceiptModifierResponse(m.ModifierName, m.PriceAdjustment)).ToList()))
                        .ToList(), o.CancelledAtUtc, o.CancellationReason))
                .SingleOrDefaultAsync();
            return receipt is null ? Results.NotFound() : Results.Ok(receipt);
        });

        orders.MapGet("/{orderNumber:long}", async (long orderNumber, AniseDbContext db) =>
        {
            var order = await db.Orders.AsNoTracking().Include(x => x.Lines).ThenInclude(x => x.Modifiers).Include(x => x.Payments).Include(x => x.StatusHistory)
                .SingleOrDefaultAsync(x => x.OrderNumber == orderNumber);
            return order is null ? Results.NotFound() : Results.Ok(order);
        });
    }

    public static (string? Status, string? Message) ParseGoogleRouteError(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("error", out var error)) return (null, null);
            var status = error.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
            var message = error.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : null;
            return (status, message);
        }
        catch (JsonException) { return (null, null); }
    }

    public static string ClassifyGoogleRouteError(int httpStatus, string? googleStatus) =>
        googleStatus is "PERMISSION_DENIED" or "UNAUTHENTICATED" || httpStatus is 401 or 403 ? "ApiRestriction" :
        googleStatus == "INVALID_ARGUMENT" || httpStatus == 400 ? "InvalidRequest" :
        googleStatus == "RESOURCE_EXHAUSTED" || httpStatus == 429 ? "Quota" :
        googleStatus is "UNAVAILABLE" or "DEADLINE_EXCEEDED" || httpStatus is 408 or 500 or 502 or 503 or 504 ? "NetworkOrGoogleUnavailable" :
        "GoogleError";

    public static string SanitizeGoogleRouteMessage(string? message, string? destination, string? placeId)
    {
        var safe = string.IsNullOrWhiteSpace(message) ? "No error message returned." : message.Trim();
        if (!string.IsNullOrWhiteSpace(destination)) safe = safe.Replace(destination, "[redacted-destination]", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(placeId)) safe = safe.Replace(placeId, "[redacted-place-id]", StringComparison.Ordinal);
        safe = System.Text.RegularExpressions.Regex.Replace(safe, "(?i)(AIza[0-9A-Za-z_-]{20,}|key[= ]+[0-9A-Za-z_-]{12,})", "[redacted-key]");
        safe = new string(safe.Where(c => !char.IsControl(c)).ToArray());
        return safe.Length <= 240 ? safe : safe[..240];
    }

    private static string SafeGoogleRouteError(string category, bool ipMentioned) => category switch
    {
        "ApiRestriction" when ipMentioned => "Google rejected the Routes request from the server network. Check the Routes key's server/IP restrictions.",
        "ApiRestriction" => "Google rejected the Routes request because of API-key or API restrictions.",
        "InvalidRequest" => "Google rejected the route request. Check the postcode or selected address.",
        "Quota" => "Google Routes quota or billing limits were reached. Enter a manual delivery charge.",
        "NetworkOrGoogleUnavailable" => "Google Routes is temporarily unavailable. Enter a manual delivery charge.",
        _ => "Google could not calculate the route. Enter a manual delivery charge."
    };

    private static int GoogleRouteHttpStatus(string category) => category switch
    {
        "InvalidRequest" => StatusCodes.Status400BadRequest,
        "Quota" => StatusCodes.Status429TooManyRequests,
        "NetworkOrGoogleUnavailable" => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status502BadGateway
    };

    private static string Slugify(string input) => string.Join('-', input.Trim().ToLowerInvariant().Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries));
    private static IResult Invalid(string key, string message) => Results.ValidationProblem(new Dictionary<string, string[]> { [key] = [message] });
}

public sealed record CreateCategoryRequest(string Name, string? Slug, int DisplayOrder = 0);
public sealed record CreateProductRequest(Guid CategoryId, string Name, string? Slug, string? Description, int DisplayOrder, List<CreateVariantRequest> Variants, bool IsVegan = false, List<Guid>? CategoryIds = null, string? ChineseName = null);
public sealed record CreateVariantRequest(string Name, string Sku, decimal Price);
public sealed record CreateModifierGroupRequest(string Name, int MinimumSelections, int MaximumSelections, List<CreateModifierRequest> Modifiers);
public sealed record CreateModifierRequest(string Name, decimal PriceAdjustment);
public sealed record UpdateCategoryRequest(string Name, bool IsAvailable);
public sealed record UpdateProductRequest(Guid CategoryId, string Name, string? Description, bool IsAvailable, bool? IsVegan = null, List<Guid>? CategoryIds = null, JsonElement ChineseName = default);
public sealed record UpdateVariantRequest(string Name, decimal Price, bool IsAvailable);
public sealed record UpdateModifierGroupRequest(string Name, int MinimumSelections, int MaximumSelections);
public sealed record UpdateModifierRequest(string Name, decimal PriceAdjustment, bool IsAvailable);
public sealed record CreateOrderRequest(Guid? CustomerId, OrderType OrderType, PaymentMethod PaymentMethod, string? CustomerName, string? CustomerPhone, string? Notes, string? DeliveryAddress, decimal DeliveryFee, string? CustomFeeDescription, decimal CustomFee, string? Source, List<CreateOrderLineRequest> Lines, int? EstimatedMinutes = null, Guid? CustomerAddressId = null, string? DeliveryInstructions = null, string? AddressProvenance = null, string? IndependentAddressBeforeGoogle = null);
public sealed record SaveCustomerAddressRequest(string Name, string Phone, string Postcode, string AddressLine1, string? AddressLine2, Guid? CustomerId = null, string? DeliveryInstructions = null, string? AddressProvenance = null, string? IndependentAddressBeforeGoogle = null);
public sealed record CreateOrderLineRequest(Guid VariantId, int Quantity, List<Guid> ModifierIds, string? Notes = null);
public sealed record MenuCategoryResponse(Guid Id, string Name, string Slug, List<MenuProductResponse> Products);
public sealed record MenuProductResponse(Guid Id, string Name, string Slug, string? Description, bool IsVegan, string? VeganSection, string? ChineseName, string? ImageUrl, List<MenuVariantResponse> Variants, List<MenuModifierGroupResponse> ModifierGroups);
public sealed record MenuVariantResponse(Guid Id, string Name, string Sku, decimal Price);
public sealed record MenuModifierGroupResponse(Guid Id, string Name, int MinimumSelections, int MaximumSelections, List<MenuModifierResponse> Modifiers);
public sealed record MenuModifierResponse(Guid Id, string Name, decimal PriceAdjustment);
public sealed record AdminCategoryResponse(Guid Id, string Name, bool IsAvailable, List<AdminProductResponse> Products);
public sealed record AdminProductResponse(Guid Id, string Name, string? Description, bool IsAvailable, bool IsVegan, string? ChineseName, string? ImageUrl,
    List<AdminVariantResponse> Variants, List<string> ModifierGroups);
public sealed record AdminVariantResponse(Guid Id, string Name, string Sku, decimal Price, bool IsAvailable);
public sealed record CreateOrderResponse(long OrderNumber, OrderStatus Status, decimal Total);
public sealed record ReceiptResponse(long OrderNumber, OrderType OrderType, OrderStatus Status,
    DateTimeOffset CreatedAtUtc, string? CustomerName, string? CustomerPhone, string? DeliveryAddress,
    string? Notes, DateTimeOffset? EstimatedAtUtc, decimal Subtotal, decimal DiscountTotal, decimal DeliveryFee,
    string? CustomFeeDescription, decimal CustomFee, decimal Total,
    ReceiptPaymentResponse? Payment, List<ReceiptLineResponse> Lines,
    DateTimeOffset? CancelledAtUtc, string? CancellationReason);
public sealed record ReceiptPaymentResponse(PaymentMethod Method, PaymentStatus Status);
public sealed record ReceiptLineResponse(string ProductName, string? ChineseName, bool IsVegan, string VariantName, int Quantity,
    decimal UnitPrice, decimal LineTotal, string? Notes, List<ReceiptModifierResponse> Modifiers);
public sealed record ReceiptModifierResponse(string ModifierName, decimal PriceAdjustment);
public sealed record PostcodeAddressResponse(string Address, string Postcode, string? Uprn, double? DistanceMiles);
public sealed record DrivingRouteRequest(string? Postcode, string? Address, string? PlaceId);
public sealed record DrivingRouteResponse(long DistanceMetres, double DistanceMiles, int DurationMinutes, decimal DeliveryFee, string? EncodedPolyline);
public sealed record OrderHistoryResponse(List<OrderHistoryItemResponse> Items, int Page, int PageSize, int TotalCount);
public sealed record OrderHistoryItemResponse(long OrderNumber, string Source, DateTimeOffset CreatedAtUtc, OrderType OrderType,
    OrderStatus Status, string? CustomerName, string? CustomerPhone, decimal Total, int ItemCount,
    ReceiptPaymentResponse? Payment, decimal CompletedRefunds, bool CanRefund, bool CanReopen);
public sealed record MenuImportRequest(List<MenuImportCategory> Categories);
public sealed record MenuImportCategory(string Name, List<MenuImportProduct> Products);
public sealed record MenuImportProduct(string Name, decimal Price, string? Description);

public sealed record ReorderRequest(List<Guid>? Ids);
