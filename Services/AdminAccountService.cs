using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;

namespace myshoppinglist_api.Services;

public sealed class AdminAccountService(MyShoppingListDbContext db, IOptions<AdminOptions> options, TimeProvider clock)
{
    private void RequireAdministrator(long administrator)
    {
        if (!options.Value.AccountIds.Contains(administrator)) throw new UserImportException(403, "Administrator access required.");
    }

    public async Task<AdminAccountPage> QueryAsync(long administrator, AdminAccountQuery request, CancellationToken ct)
    {
        RequireAdministrator(administrator);
        if (request.State is not (null or "" or "trial" or "free" or "paid" or "suspended")
            || request.Sort is not ("created" or "email" or "contact" or "lists" or "saved")
            || request.Direction is not ("asc" or "desc") || request.Page < 1 || request.PageSize is < 1 or > 100
            || request.Search?.Length > 200)
            throw new UserImportException(400, "Choose valid account search, filter, sorting and page options (up to 100 accounts per page).");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var accounts = db.UserAccounts.AsNoTracking();
        accounts = request.State switch {
            "trial" => accounts.Where(a => a.IsTrial),
            "free" => accounts.Where(a => !a.IsTrial && !a.IsPaid),
            "paid" => accounts.Where(a => !a.IsTrial && a.IsPaid),
            "suspended" => accounts.Where(a => !a.IsActive),
            _ => accounts
        };
        var search = request.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(search))
        {
            if (long.TryParse(search, out var accountId)) accounts = accounts.Where(a => a.Id == accountId);
            else accounts = accounts.Where(a => a.DisplayName.ToLower().Contains(search)
                || a.Email != null && a.Email.ToLower().Contains(search));
        }
        var total = await accounts.CountAsync(ct);
        var pages = Math.Max(1, (int)(((long)total + request.PageSize - 1) / request.PageSize));
        var page = Math.Min(request.Page, pages);
        var projected = accounts.Select(a => new AdminAccountSummary {
            Id = a.Id, Email = a.Email, DisplayName = a.DisplayName, IsPaid = a.IsPaid, IsTrial = a.IsTrial, IsActive = a.IsActive,
            ContributionBlocked = a.ContributionBlocked, ContributionEnabled = a.ContributionEnabled, RestrictionReason = a.RestrictionReason,
            CreatedDate = a.CreatedDate, UpdatedDate = a.UpdatedDate, ExpiresDate = a.ExpiresDate,
            LastSessionContact = db.UserSessions.Where(s => s.UserAccountId == a.Id).Max(s => (DateTime?)(s.LastSeenDate ?? s.CreatedDate)),
            LastItemSave = db.UserProductActivities.Where(p => p.UserAccountId == a.Id).Max(p => (DateTime?)p.AddedDate),
            ListCount = db.ShoppingLists.Count(l => l.UserAccountId == a.Id),
            SavedItemCount = db.UserProductActivities.Count(p => p.UserAccountId == a.Id)
        });
        var descending = request.Direction == "desc";
        // Null email/contact values are always last. Account ID breaks ties across pages.
        IOrderedQueryable<AdminAccountSummary> ordered = request.Sort switch {
            "email" => descending ? projected.OrderBy(a => a.Email == null).ThenByDescending(a => a.Email!.ToLower())
                : projected.OrderBy(a => a.Email == null).ThenBy(a => a.Email!.ToLower()),
            "contact" => descending ? projected.OrderBy(a => a.LastSessionContact == null).ThenByDescending(a => a.LastSessionContact)
                : projected.OrderBy(a => a.LastSessionContact == null).ThenBy(a => a.LastSessionContact),
            "lists" => descending ? projected.OrderByDescending(a => a.ListCount) : projected.OrderBy(a => a.ListCount),
            "saved" => descending ? projected.OrderByDescending(a => a.SavedItemCount) : projected.OrderBy(a => a.SavedItemCount),
            _ => descending ? projected.OrderByDescending(a => a.CreatedDate) : projected.OrderBy(a => a.CreatedDate)
        };
        var items = await ordered.ThenBy(a => a.Id).Skip((page - 1) * request.PageSize).Take(request.PageSize).ToArrayAsync(ct);
        await tx.CommitAsync(ct);
        return new(items, total, page, request.PageSize, pages);
    }

    public async Task<AdminAccountUsage> UsageAsync(long administrator, long id, CancellationToken ct)
    {
        RequireAdministrator(administrator);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        if (!await db.UserAccounts.AnyAsync(a => a.Id == id, ct)) throw new UserImportException(404, "Account not found.");
        var now = clock.GetUtcNow().UtcDateTime;
        var lists = db.ShoppingLists.Where(l => l.UserAccountId == id);
        var saves = db.UserProductActivities.Where(p => p.UserAccountId == id);
        var sessions = db.UserSessions.Where(s => s.UserAccountId == id);
        var windows = new List<AdminUsageWindow>();
        foreach (var days in new[] { 7, 30 })
        {
            var from = now.AddDays(-days);
            var jobs = await db.ProductImportJobs.Where(j => j.UserAccountId == id && j.CreatedDate >= from && j.CreatedDate <= now)
                .GroupBy(j => j.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Status, g => g.Count, ct);
            windows.Add(new(days, from, await saves.CountAsync(p => p.AddedDate >= from && p.AddedDate <= now, ct),
                jobs.GetValueOrDefault(ProductImportJobStatus.Queued), jobs.GetValueOrDefault(ProductImportJobStatus.Processing),
                jobs.GetValueOrDefault(ProductImportJobStatus.Completed), jobs.GetValueOrDefault(ProductImportJobStatus.Partial),
                jobs.GetValueOrDefault(ProductImportJobStatus.Failed), jobs.GetValueOrDefault(ProductImportJobStatus.Cancelled)));
        }
        var result = new AdminAccountUsage(id, now, await lists.CountAsync(l => !l.IsArchived, ct), await lists.CountAsync(l => l.IsArchived, ct),
            await saves.CountAsync(ct), await sessions.MaxAsync(s => (DateTime?)(s.LastSeenDate ?? s.CreatedDate), ct),
            await sessions.CountAsync(s => s.RevokedDate == null && s.ExpiresDate > now, ct),
            await db.ExtensionDevices.CountAsync(d => d.UserAccountId == id && d.RevokedAt == null
                && d.UserSession.RevokedDate == null && d.UserSession.ExpiresDate > now, ct), windows.ToArray());
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task UpdateAsync(long administrator, long id, AdminAccountUpdate change, CancellationToken ct)
    {
        if (!options.Value.AccountIds.Contains(administrator)) throw new UserImportException(403, "Administrator access required.");
        if (string.IsNullOrWhiteSpace(change.Reason) || change.Reason.Length > 1000)
            throw new UserImportException(400, "Enter a review reason of at most 1000 characters.");
        if (options.Value.AccountIds.Contains(id) && (!change.IsActive || change.ContributionBlocked))
            throw new UserImportException(400, "Administrator accounts cannot be restricted here.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ProductService.LockCatalogueAsync(db, ct);
        var account = await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(ct)
            ?? throw new UserImportException(404, "Account not found.");
        if (account.UpdatedDate != change.ExpectedUpdatedDate) throw new UserImportException(409, "Account changed. Refresh before saving.");
        static string Snapshot(UserAccount a) => JsonSerializer.Serialize(new { a.IsPaid, a.IsActive, a.ContributionBlocked });
        var before = Snapshot(account);
        account.IsPaid = change.IsPaid; account.IsActive = change.IsActive;
        account.ContributionBlocked = change.ContributionBlocked; account.RestrictionReason = change.Reason.Trim();
        account.UpdatedDate = clock.GetUtcNow().UtcDateTime;
        if (!account.IsActive)
            await db.UserSessions.Where(s => s.UserAccountId == id && s.RevokedDate == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedDate, (DateTime?)account.UpdatedDate), ct);
        if (!account.IsActive || account.ContributionBlocked)
            await db.ColesExtensionTasks.Where(t => t.ContributorAccountId == id && t.Status == "Processing")
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "Waiting").SetProperty(t => t.ClaimToken, (Guid?)null)
                    .SetProperty(t => t.WorkerId, (string?)null).SetProperty(t => t.LeaseExpiresAt, (DateTime?)null)
                    .SetProperty(t => t.ContributorAccountId, (long?)null).SetProperty(t => t.Attempts, 0), ct);
        db.AccountAdminAudits.Add(new() { AdministratorId = administrator, AccountId = id, BeforeJson = before,
            AfterJson = Snapshot(account), Reason = change.Reason.Trim(), CreatedAt = account.UpdatedDate });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }
}
