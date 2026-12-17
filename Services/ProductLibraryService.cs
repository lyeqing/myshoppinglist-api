using Microsoft.EntityFrameworkCore;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;

namespace myshoppinglist_api.Services;

public sealed class ProductLibraryService(MyShoppingListDbContext db, TimeProvider clock)
{
    private async Task RegisteredAsync(long accountId, CancellationToken ct)
    {
        var account = await db.UserAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == accountId && a.IsActive, ct);
        if (account is null) throw new UserImportException(401, "Sign in to use your saved products.");
        if (account.IsTrial) throw new UserImportException(403, "Create an account to save Favorites and Essentials and keep product history.");
    }

    private IQueryable<Product> Known(long accountId) => db.Products.Where(p => !p.IsDeleted
        && (p.UserAccountId == null || p.UserAccountId == accountId) &&
        (db.UserProductActivities.Any(a => a.UserAccountId == accountId && a.ProductId == p.Id)
         || db.UserProductPreferences.Any(a => a.UserAccountId == accountId && a.ProductId == p.Id)
         || db.ShoppingListProducts.Any(i => i.ProductId == p.Id && i.ShoppingList.UserAccountId == accountId)));

    public async Task<ProductPreferenceResponse[]> PreferencesAsync(long accountId, long[] ids, CancellationToken ct)
    {
        await RegisteredAsync(accountId, ct);
        if (ids.Length is < 1 or > 50 || ids.Any(id => id <= 0)) throw new UserImportException(400, "Send between 1 and 50 valid product IDs.");
        return await Known(accountId).Where(p => ids.Contains(p.Id)).Select(p => new ProductPreferenceResponse(p.Id,
            db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsFavorite),
            db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsEssential))).ToArrayAsync(ct);
    }

    public async Task<ProductPreferenceResponse> SavePreferenceAsync(long accountId, long productId, ProductPreferenceUpdate request, CancellationToken ct)
    {
        if (request.ExpectedAccountId != accountId) throw new UserImportException(409, "Your account changed. Reload before saving.");
        if (request.Kind is not ("favorite" or "essential")) throw new UserImportException(400, "Choose Favorite or Essential.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id" = {accountId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            await RegisteredAsync(accountId, ct);
            if (!await Known(accountId).AnyAsync(p => p.Id == productId, ct)) throw new UserImportException(404, "This product was not found in your products.");
            var preference = await db.UserProductPreferences.SingleOrDefaultAsync(p => p.UserAccountId == accountId && p.ProductId == productId, ct);
            if (preference is null)
            {
                preference = new() { UserAccountId = accountId, ProductId = productId };
                db.UserProductPreferences.Add(preference);
            }
            if (request.Kind == "favorite") preference.IsFavorite = request.Selected;
            else preference.IsEssential = request.Selected;
            preference.UpdatedDate = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(productId, preference.IsFavorite, preference.IsEssential);
        }
        finally { db.ChangeTracker.Clear(); }
    }

    public async Task<ProductLibraryPage> ReadAsync(long accountId, string view, string filter, string? search, int offset, int pageSize, CancellationToken ct)
    {
        if (view is not ("history" or "favorites" or "essentials")) throw new UserImportException(400, "Invalid product view.");
        return await ReadCoreAsync(accountId, view, filter, search, offset, pageSize, ct);
    }

    public Task<ProductLibraryPage> SearchAsync(long accountId, string? search, int offset, int pageSize, CancellationToken ct) =>
        ReadCoreAsync(accountId, "all", "all", search, offset, pageSize, ct);

    private async Task<ProductLibraryPage> ReadCoreAsync(long accountId, string view, string filter, string? search, int offset, int pageSize, CancellationToken ct)
    {
        await RegisteredAsync(accountId, ct);
        if (filter is not ("all" or "purchased" or "unpurchased")
            || offset < 0 || offset > 100000 || pageSize is < 1 or > 50 || search?.Length > 100)
            throw new UserImportException(400, "Invalid product filters. Use a search of at most 100 characters.");
        var query = Known(accountId);
        if (view == "history") query = query.Where(p => db.UserProductActivities.Any(a => a.UserAccountId == accountId && a.ProductId == p.Id));
        if (view == "favorites") query = query.Where(p => db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsFavorite));
        if (view == "essentials") query = query.Where(p => db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsEssential));
        if (filter == "purchased") query = query.Where(p => db.UserProductActivities.Any(a => a.UserAccountId == accountId && a.ProductId == p.Id && a.PurchasedDate != null));
        if (filter == "unpurchased") query = query.Where(p => !db.UserProductActivities.Any(a => a.UserAccountId == accountId && a.ProductId == p.Id && a.PurchasedDate != null));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(p => EF.Functions.ILike(p.Name, pattern, "\\") || p.Brand != null && EF.Functions.ILike(p.Brand, pattern, "\\"));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(p => db.UserProductActivities.Where(a => a.UserAccountId == accountId && a.ProductId == p.Id).Max(a => (DateTime?)a.AddedDate))
            .ThenByDescending(p => p.Id).Skip(offset).Take(pageSize).Select(p => new ProductLibraryItem(
                new(p.Id, p.Name, p.Brand, p.Variant, p.PackQuantity, p.PackSize, p.PackUnit, p.ImageUrl),
                db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsFavorite),
                db.UserProductPreferences.Any(f => f.UserAccountId == accountId && f.ProductId == p.Id && f.IsEssential),
                db.UserProductActivities.Where(a => a.UserAccountId == accountId && a.ProductId == p.Id).Max(a => (DateTime?)a.AddedDate),
                db.UserProductActivities.Where(a => a.UserAccountId == accountId && a.ProductId == p.Id).Max(a => a.PurchasedDate),
                db.UserProductActivities.Count(a => a.UserAccountId == accountId && a.ProductId == p.Id))).ToArrayAsync(ct);
        return new(accountId, rows, total, offset + rows.Length < total ? offset + rows.Length : null);
    }

    public Task<ProductLibraryAddResponse> AddAsync(long accountId, long productId, long listId, ProductLibraryAddRequest request, CancellationToken ct) =>
        AddCoreAsync(accountId, productId, listId, request, 1, true, ct);

    internal Task<ProductLibraryAddResponse> AddOwnedAsync(long accountId, long productId, long listId, int quantity, CancellationToken ct) =>
        AddCoreAsync(accountId, productId, listId, new(accountId), quantity, false, ct);

    private async Task<ProductLibraryAddResponse> AddCoreAsync(long accountId, long productId, long listId,
        ProductLibraryAddRequest request, int quantity, bool knownOnly, CancellationToken ct)
    {
        if (request.ExpectedAccountId != accountId) throw new UserImportException(409, "Your account changed. Reload before adding products.");
        await using var transaction = await WriteTransactionScope.BeginAsync(db, ct);
        try
        {
            await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id" = {accountId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            await RegisteredAsync(accountId, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var list = await db.ShoppingLists.FromSqlInterpolated($"""SELECT * FROM "ShoppingLists" WHERE "Id" = {listId} AND "UserAccountId" = {accountId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (list is null || list.IsArchived || list.ExpiresDate <= now) throw new UserImportException(404, "Choose an active shopping list.");
            var eligible = knownOnly ? Known(accountId) : db.Products.Where(p => p.UserAccountId == accountId && !p.IsDeleted);
            if (!await eligible.AnyAsync(p => p.Id == productId, ct)) throw new UserImportException(404, "This product was not found in your products.");
            var item = await db.ShoppingListProducts.SingleOrDefaultAsync(i => i.ShoppingListId == listId && i.ProductId == productId, ct);
            var exists = item is not null;
            if (item is null)
            {
                item = new() { ShoppingListId = listId, ProductId = productId, Quantity = quantity, AddedDate = now, UpdatedDate = now };
                db.ShoppingListProducts.Add(item);
                list.UpdatedDate = now > list.UpdatedDate ? now : list.UpdatedDate.AddTicks(10);
                await TrackActivityAsync(db, accountId, item, ct);
                await db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
            return new(item.Id, exists);
        }
        finally { db.ChangeTracker.Clear(); }
    }

    internal static IQueryable<ShoppingListProduct> GenericLines(MyShoppingListDbContext db, long account, long list) =>
        db.ShoppingListProducts.Where(i => i.ShoppingListId == list && i.ShoppingList.UserAccountId == account &&
            !i.IsHidden && !i.IsPurchased && i.ResearchGroupId == null && i.PreferredShopId == null &&
            !i.Product.IsDeleted && i.Product.UserAccountId == account && i.Product.Brand == null && i.Product.Variant == null &&
            i.Product.PackSize == null && i.Product.PackUnit == null && i.Product.PackQuantity == null &&
            i.Product.GTIN == null && i.Product.ModelNumber == null && i.Product.ManufacturerPartNumber == null &&
            !db.ShopProducts.Any(m => m.ProductId == i.ProductId));

    // Called inside the research selection transaction after the account lock.
    internal async Task<ProductLibraryAddResponse> RepairGenericAsync(long account, ResearchSelection request,
        Product replacement, string reportedName, Guid groupId, CancellationToken ct)
    {
        var list = await db.ShoppingLists.FromSqlInterpolated($"""SELECT * FROM "ShoppingLists" WHERE "Id" = {request.ListId} AND "UserAccountId" = {account} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (list is null || list.IsArchived || list.ExpiresDate <= now || replacement.UserAccountId != account || replacement.IsDeleted)
            throw new UserImportException(404, "Choose an active shopping list.");
        var item = await db.ShoppingListProducts.FromSqlInterpolated($"""SELECT * FROM "ShoppingListProducts" WHERE "Id" = {request.ExistingItemId!.Value} AND "ShoppingListId" = {list.Id} FOR UPDATE""")
            .Include(i => i.Product).SingleOrDefaultAsync(ct);
        if (item is null || item.Product.UserAccountId != account || item.Product.IsDeleted)
            throw new UserImportException(404, "Shopping item not found.");
        if (item.UpdatedDate != request.ExpectedUpdatedAt || item.Quantity != request.Quantity || item.IsHidden || item.IsPurchased)
            throw new UserImportException(409, "This item changed. Reload it before choosing a price.");
        var original = item.Product;
        var names = new ProductNormalisationService();
        if (original.Id == replacement.Id || names.Text(original.Name).Length == 0 ||
            names.Text(original.Name) != names.Text(reportedName) ||
            !await GenericLines(db, account, list.Id).AnyAsync(i => i.Id == item.Id, ct))
            throw new UserImportException(409, "Choose the same named product and pack for an unpriced item.");
        if (await db.ShoppingListProducts.AnyAsync(i => i.ShoppingListId == list.Id &&
            (i.ProductId == replacement.Id || i.ResearchGroupId == groupId), ct))
            throw new UserImportException(409, "This product or group is already on the list. Review it before continuing.");
        // ProductId is part of an alternate key. Update the locked row directly so
        // dependent jobs or substitutions block the change instead of cascading deletes.
        db.Entry(item).State = EntityState.Detached;
        try
        {
            var changed = await db.ShoppingListProducts.Where(i => i.Id == item.Id && i.ShoppingListId == list.Id
                && i.ProductId == original.Id && i.UpdatedDate == request.ExpectedUpdatedAt)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.ProductId, replacement.Id), ct);
            if (changed != 1) throw new UserImportException(409, "This item changed. Reload before choosing a price.");
        }
        catch (Npgsql.PostgresException e) when (e.SqlState is Npgsql.PostgresErrorCodes.ForeignKeyViolation or Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            throw new UserImportException(409, "This line has linked activity or a duplicate. Review the list before retrying.");
        }
        list.UpdatedDate = now > list.UpdatedDate ? now : list.UpdatedDate.AddTicks(10);
        await db.SaveChangesAsync(ct);
        return new(item.Id, false);
    }

    public async Task<ProductLibraryAddResponse> AddGenericAsync(long accountId, long listId, string name, int quantity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new UserImportException(400, "Enter a product name.");
        name = name.Trim();
        if (name.Length is < 1 or > 200 || quantity <= 0) throw new UserImportException(400, "Use a product name of 1–200 characters and a positive quantity.");
        await using var transaction = await WriteTransactionScope.BeginAsync(db, ct);
        try
        {
            await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id" = {accountId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            await RegisteredAsync(accountId, ct);
            var now = new DateTime(clock.GetUtcNow().UtcTicks / 10 * 10, DateTimeKind.Utc);
            var list = await db.ShoppingLists.FromSqlInterpolated($"""SELECT * FROM "ShoppingLists" WHERE "Id" = {listId} AND "UserAccountId" = {accountId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (list is null || list.IsArchived || list.ExpiresDate <= now) throw new UserImportException(404, "Choose an active shopping list.");
            // A generic item has no invented brand, size, retailer identity or price.
            var pattern = name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var product = await db.Products.Where(p => p.UserAccountId == accountId && !p.IsDeleted && p.Brand == null && p.Variant == null
                && p.ManufacturerPartNumber == null && p.ModelNumber == null
                && p.GTIN == null && p.PackQuantity == null && p.PackSize == null && p.PackUnit == null
                && !db.ShopProducts.Any(m => m.ProductId == p.Id) && EF.Functions.ILike(p.Name, pattern, "\\"))
                .OrderBy(p => p.Id).FirstOrDefaultAsync(ct);
            if (product is null)
            {
                product = new() { UserAccountId = accountId, Name = name, CreatedDate = now, UpdatedDate = now };
                db.Products.Add(product);
                await db.SaveChangesAsync(ct);
            }
            var item = await db.ShoppingListProducts.SingleOrDefaultAsync(i => i.ShoppingListId == listId && i.ProductId == product.Id, ct);
            var exists = item is not null;
            if (item is null)
            {
                item = new() { ShoppingListId = listId, ProductId = product.Id, Quantity = quantity, AddedDate = now, UpdatedDate = now };
                db.ShoppingListProducts.Add(item);
                list.UpdatedDate = now > list.UpdatedDate ? now : list.UpdatedDate.AddTicks(10);
                await TrackActivityAsync(db, accountId, item, ct);
                await db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
            return new(item.Id, exists);
        }
        finally { db.ChangeTracker.Clear(); }
    }

    // Call inside the caller's account-locked transaction, before SaveChanges.
    public static async Task TrackActivityAsync(MyShoppingListDbContext db, long accountId, ShoppingListProduct item, CancellationToken ct)
    {
        var activity = item.Id > 0 ? await db.UserProductActivities.SingleOrDefaultAsync(a => a.ShoppingListProductId == item.Id, ct) : null;
        if (activity is null)
        {
            activity = new() { UserAccountId = accountId, ProductId = item.ProductId, ShoppingListProduct = item, AddedDate = item.AddedDate };
            db.UserProductActivities.Add(activity);
        }
        activity.Quantity = item.Quantity;
        activity.PurchasedDate = item.IsPurchased ? item.PurchasedDate : null;
    }

    public static async Task SeedEssentialsAsync(MyShoppingListDbContext db, ShoppingList list, CancellationToken ct)
    {
        var ids = await db.UserProductPreferences.Where(p => p.UserAccountId == list.UserAccountId && p.IsEssential && !p.Product.IsDeleted
            && (p.Product.UserAccountId == null || p.Product.UserAccountId == list.UserAccountId)).Select(p => p.ProductId).ToArrayAsync(ct);
        foreach (var id in ids)
        {
            var item = new ShoppingListProduct { ShoppingList = list, ProductId = id, Quantity = 1, AddedDate = list.CreatedDate, UpdatedDate = list.CreatedDate };
            db.ShoppingListProducts.Add(item);
            await TrackActivityAsync(db, list.UserAccountId, item, ct);
        }
    }
}
