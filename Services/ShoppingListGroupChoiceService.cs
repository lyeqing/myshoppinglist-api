using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;

namespace myshoppinglist_api.Services;

public sealed class ShoppingListGroupChoiceService(MyShoppingListDbContext db, TimeProvider clock)
{
    public static string Revision(IEnumerable<ShoppingListProduct> rows) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join(";", rows.OrderBy(i => i.Id).Select(i => $"{i.Id}:{i.UpdatedDate.Ticks}:{i.IsGroupChoice}:{i.PreferredShopId}:{i.Quantity}")))));

    public async Task ChooseAsync(long accountId, long listId, long itemId, ShoppingListGroupChoiceRequest request, CancellationToken ct)
    {
        if (request.ExpectedAccountId != accountId) throw new UserImportException(409, "Your account changed. Reload your list.");
        if (request.GroupId == Guid.Empty || string.IsNullOrWhiteSpace(request.ExpectedRevision) || request.ShopId <= 0)
            throw new UserImportException(400, "Choose a saved product and store.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var account = await db.UserAccounts.FromSqlInterpolated($"SELECT * FROM \"UserAccounts\" WHERE \"Id\" = {accountId} FOR UPDATE").SingleOrDefaultAsync(ct);
            var list = await db.ShoppingLists.FromSqlInterpolated($"SELECT * FROM \"ShoppingLists\" WHERE \"Id\" = {listId} AND \"UserAccountId\" = {accountId} FOR UPDATE").SingleOrDefaultAsync(ct);
            var now = new DateTime(clock.GetUtcNow().UtcTicks / 10 * 10, DateTimeKind.Utc);
            if (account is not { IsActive: true } || account.IsTrial && account.ExpiresDate <= now || list is null || list.IsArchived || list.ExpiresDate <= now)
                throw new UserImportException(404, "The shopping list was not found.");
            var rows = await db.ShoppingListProducts.Where(i => i.ShoppingListId == listId && i.ResearchGroupId == request.GroupId).ToArrayAsync(ct);
            var item = rows.SingleOrDefault(i => i.Id == itemId) ?? throw new UserImportException(404, "The product group was not found.");
            if (!await db.ResearchJobs.AnyAsync(j => j.Id == request.GroupId && j.UserAccountId == accountId, ct))
                throw new UserImportException(404, "The product group was not found.");
            // Exact replay succeeds, but cannot overwrite a newer selection.
            if (item.IsGroupChoice && item.PreferredShopId == request.ShopId) { await tx.CommitAsync(ct); return; }
            if (item.IsPurchased || item.IsHidden) throw new UserImportException(409, "Choose an active, unpurchased option. Undo its purchase or hidden state first.");
            if (Revision(rows) != request.ExpectedRevision) throw new UserImportException(409, "This group changed. Reload before choosing an option.");
            if (!await db.ShopProducts.AnyAsync(m => m.ProductId == item.ProductId && m.ShopId == request.ShopId && m.IsActive && m.Shop.IsActive
                    && !m.Product.IsDeleted && m.Product.UserAccountId == accountId && m.UserAccountId == accountId, ct)
                || !await ShoppingPreferencesService.AllowsAsync(db, accountId, request.ShopId, ct))
                throw new UserImportException(409, "This store option is no longer available.");
            foreach (var row in rows.Where(r => r.IsGroupChoice))
            {
                row.IsGroupChoice = false;
                row.UpdatedDate = now > row.UpdatedDate ? now : row.UpdatedDate.AddTicks(10);
            }
            // Release the filtered unique index before assigning the replacement.
            await db.SaveChangesAsync(ct);
            item.IsGroupChoice = true; item.PreferredShopId = request.ShopId;
            item.UpdatedDate = now > item.UpdatedDate ? now : item.UpdatedDate.AddTicks(10);
            list.UpdatedDate = item.UpdatedDate > list.UpdatedDate ? item.UpdatedDate : list.UpdatedDate.AddTicks(10);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally { db.ChangeTracker.Clear(); }
    }
}
