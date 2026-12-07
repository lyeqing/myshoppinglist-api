using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;
using myshoppinglist_api.Security;
using myshoppinglist_api.Services;

namespace myshoppinglist_api.Tests;

[Collection("Import worker database")]
public class AdminAccountTests
{
    [PostgreSqlFact]
    public async Task Account_query_search_sort_pagination_and_validation_are_relational_and_stable()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var db = PersistenceScope.Context();
        var owner = TestAccount(); owner.DisplayName = "Owner";
        var people = Enumerable.Range(0, 106).Select(i => {
            var a = TestAccount(); a.Email = $"person{i:D3}@example.test"; a.DisplayName = $"Person {i:D3}";
            a.CreatedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); a.IsPaid = i % 2 == 0; return a;
        }).ToArray();
        people[0].IsTrial = true; people[0].Email = null; people[0].IsPaid = false;
        people[0].PasswordHash = null; people[0].PasswordSalt = null; people[0].ExpiresDate = DateTime.UtcNow.AddDays(1);
        people[1].IsActive = false;
        db.Add(owner); db.AddRange(people); await db.SaveChangesAsync();
        db.ShoppingLists.AddRange(new ShoppingList { UserAccountId = people[42].Id, Name = "First", CreatedDate = DateTime.UtcNow, UpdatedDate = DateTime.UtcNow },
            new ShoppingList { UserAccountId = people[42].Id, Name = "Second", CreatedDate = DateTime.UtcNow, UpdatedDate = DateTime.UtcNow });
        var product = new Product { UserAccountId = people[43].Id, Name = "Usage fixture", CreatedDate = DateTime.UtcNow, UpdatedDate = DateTime.UtcNow };
        db.Products.Add(product); await db.SaveChangesAsync();
        db.UserProductActivities.Add(new() { UserAccountId = people[43].Id, ProductId = product.Id, AddedDate = DateTime.UtcNow });
        var token = new string('d', 64); db.UserSessions.Add(Session(owner.Id, token)); await db.SaveChangesAsync();
        await using var app = new ContributionTestApp(owner.Id); using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        async Task<AdminAccountPage> Query(string parameters) => (await client.GetFromJsonAsync<AdminAccountPage>("/api/admin/accounts/query?" + parameters))!;
        var first = await Query("sort=created&direction=asc&pageSize=25");
        var second = await Query("sort=created&direction=asc&pageSize=25&page=2");
        Assert.Equal(107, first.Total); Assert.Equal(5, first.TotalPages); Assert.Equal(25, first.Items.Length);
        Assert.Empty(first.Items.Select(a => a.Id).Intersect(second.Items.Select(a => a.Id)));
        Assert.Equal(people.Take(25).Select(a => a.Id), first.Items.Select(a => a.Id));
        var last = await Query("page=2147483647&pageSize=25"); Assert.Equal(5, last.Page); Assert.Equal(7, last.Items.Length);
        Assert.Single((await Query("search=PeRsOn%20042")).Items);
        Assert.Single((await Query("search=PERSON042%40EXAMPLE.TEST")).Items);
        Assert.Equal(people[42].Id, Assert.Single((await Query("search=" + people[42].Id)).Items).Id);
        var empty = await Query("search=no-such-account&page=7"); Assert.Equal(0, empty.Total); Assert.Equal(1, empty.Page); Assert.Empty(empty.Items);
        Assert.Equal(people[0].Id, Assert.Single((await Query("state=trial")).Items).Id);
        Assert.Equal(people[1].Id, Assert.Single((await Query("state=suspended")).Items).Id);
        Assert.All((await Query("state=paid&pageSize=100")).Items, a => { Assert.True(a.IsPaid); Assert.False(a.IsTrial); });
        Assert.All((await Query("state=free&pageSize=100")).Items, a => { Assert.False(a.IsPaid); Assert.False(a.IsTrial); });
        foreach (var sort in new[] { "email", "contact", "lists", "saved", "created" })
        foreach (var direction in new[] { "asc", "desc" })
            Assert.NotEmpty((await Query($"sort={sort}&direction={direction}")).Items);
        Assert.Null((await Query("sort=email&direction=asc&pageSize=100&page=2")).Items.Last().Email);
        Assert.Equal(people[42].Id, (await Query("sort=lists")).Items[0].Id);
        Assert.Equal(people[43].Id, (await Query("sort=saved")).Items[0].Id);
        Assert.Equal(owner.Id, (await Query("sort=contact&direction=asc")).Items[0].Id);
        Assert.Equal(owner.Id, (await Query("sort=contact&direction=desc")).Items[0].Id);
        foreach (var invalid in new[] { "page=0", "pageSize=0", "pageSize=101", "page=-1", "sort=password", "direction=sideways", "state=unknown", "page=bad", "search=" + new string('a', 201) })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/admin/accounts/query?" + invalid)).StatusCode);
        var response = await client.GetAsync("/api/admin/accounts/query"); Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/accounts")).StatusCode);
    }

    [PostgreSqlFact]
    public async Task Only_allowlisted_active_registered_sessions_can_read_account_pages_or_usage()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var db = PersistenceScope.Context();
        var owner = TestAccount(); var customer = TestAccount(); db.AddRange(owner, customer); await db.SaveChangesAsync();
        var ownerToken = new string('d', 64); var customerToken = new string('e', 64);
        var session = Session(owner.Id, ownerToken); db.AddRange(session, Session(customer.Id, customerToken)); await db.SaveChangesAsync();
        await using var app = new ContributionTestApp(owner.Id); using var client = app.CreateClient();
        var routes = new[] { "/api/admin/accounts", "/api/admin/accounts/query", $"/api/admin/accounts/{customer.Id}/usage", $"/api/admin/accounts/{customer.Id}/review", "/api/admin/session" };
        foreach (var route in routes) Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        foreach (var route in routes) Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(routes[1])).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
        foreach (var route in routes) Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/admin/accounts/9223372036854775807/usage")).StatusCode);
        var service = new AdminAccountService(db, Microsoft.Extensions.Options.Options.Create(new AdminOptions { AccountIds = [owner.Id] }), TimeProvider.System);
        Assert.Equal(403, (await Assert.ThrowsAsync<UserImportException>(() => service.QueryAsync(customer.Id, new(), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<UserImportException>(() => service.UsageAsync(customer.Id, owner.Id, default))).Status);
        session.ExpiresDate = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(routes[1])).StatusCode);
        session.ExpiresDate = DateTime.UtcNow.AddHours(1); session.RevokedDate = DateTime.UtcNow; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(routes[1])).StatusCode);
        session.RevokedDate = null; owner.IsActive = false; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(routes[1])).StatusCode);
        owner.IsActive = true; owner.IsTrial = true; owner.Email = null; owner.PasswordHash = null; owner.PasswordSalt = null;
        owner.ExpiresDate = DateTime.UtcNow.AddDays(1); await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(routes[1])).StatusCode);
    }

    [PostgreSqlFact]
    public async Task Usage_counts_only_the_selected_account_and_distinguishes_windows_and_current_import_outcomes()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var db = PersistenceScope.Context();
        var now = DateTime.UtcNow; var owner = TestAccount(); var other = TestAccount(); db.AddRange(owner, other); await db.SaveChangesAsync();
        var list = new ShoppingList { UserAccountId = owner.Id, Name = "Fixture", CreatedDate = now, UpdatedDate = now };
        var archived = new ShoppingList { UserAccountId = owner.Id, Name = "Archived", IsArchived = true, CreatedDate = now, UpdatedDate = now };
        var otherList = new ShoppingList { UserAccountId = other.Id, Name = "Other", CreatedDate = now, UpdatedDate = now };
        db.AddRange(list, archived, otherList); await db.SaveChangesAsync();
        foreach (var status in Enum.GetValues<ProductImportJobStatus>()) db.ProductImportJobs.Add(new() {
            UserAccountId = owner.Id, ShoppingListId = list.Id, SourceUrl = "https://example.test/product", NormalisedSourceUrl = "https://example.test/product",
            Status = status, CreatedDate = now.AddDays(-1), AttemptCount = 3,
            ClaimToken = status == ProductImportJobStatus.Processing ? Guid.NewGuid() : null,
            LeaseExpiresDate = status == ProductImportJobStatus.Processing ? now.AddMinutes(1) : null });
        db.ProductImportJobs.Add(new() { UserAccountId = owner.Id, ShoppingListId = list.Id, SourceUrl = "https://example.test/older", NormalisedSourceUrl = "https://example.test/older", Status = ProductImportJobStatus.Completed, CreatedDate = now.AddDays(-10) });
        db.ProductImportJobs.Add(new() { UserAccountId = other.Id, ShoppingListId = otherList.Id, SourceUrl = "https://example.test/other", NormalisedSourceUrl = "https://example.test/other", Status = ProductImportJobStatus.Completed, CreatedDate = now.AddDays(-1) });
        var active = Session(owner.Id, new string('d', 64)); var expired = Session(owner.Id, new string('e', 64)); expired.ExpiresDate = now.AddMinutes(-1);
        var revoked = Session(owner.Id, new string('f', 64)); revoked.RevokedDate = now;
        db.AddRange(active, expired, revoked); await db.SaveChangesAsync();
        var product = new Product { UserAccountId = owner.Id, Name = "Saved fixture", CreatedDate = now, UpdatedDate = now };
        var otherProduct = new Product { UserAccountId = other.Id, Name = "Other fixture", CreatedDate = now, UpdatedDate = now };
        db.AddRange(product, otherProduct); await db.SaveChangesAsync();
        foreach (var days in new[] { 1, 7, 10, 30, 40 }) db.UserProductActivities.Add(new() { UserAccountId = owner.Id, ProductId = product.Id, AddedDate = now.AddDays(-days), Quantity = 5 });
        db.UserProductActivities.Add(new() { UserAccountId = other.Id, ProductId = otherProduct.Id, AddedDate = now.AddDays(-1) });
        db.ExtensionDevices.Add(new() { UserAccountId = owner.Id, UserSessionId = active.Id, TokenHash = new string('a', 64), InstallationId = Guid.NewGuid(), LinkedAt = now });
        db.ExtensionDevices.Add(new() { UserAccountId = owner.Id, UserSessionId = expired.Id, TokenHash = new string('b', 64), InstallationId = Guid.NewGuid(), LinkedAt = now });
        await db.SaveChangesAsync();
        var clock = new AccountSecurityTests.SecurityClock { Now = new DateTimeOffset(now) };
        var service = new AdminAccountService(db, Microsoft.Extensions.Options.Options.Create(new AdminOptions { AccountIds = [owner.Id] }), clock);
        var usage = await service.UsageAsync(owner.Id, owner.Id, default);
        Assert.Equal(1, usage.CurrentLists); Assert.Equal(1, usage.ArchivedLists); Assert.Equal(1, usage.ActiveSessions); Assert.Equal(1, usage.LinkedExtensionDevices);
        Assert.Equal(5, usage.SavedItemRecords); Assert.NotNull(usage.LastSessionContact);
        var week = usage.Windows.Single(w => w.Days == 7); var month = usage.Windows.Single(w => w.Days == 30);
        Assert.Equal(1, week.ImportsCompleted); Assert.Equal(2, month.ImportsCompleted);
        Assert.Equal(2, week.SavedItemRecords); Assert.Equal(4, month.SavedItemRecords);
        Assert.Equal(1, week.ImportsQueued); Assert.Equal(1, week.ImportsProcessing); Assert.Equal(1, week.ImportsPartial); Assert.Equal(1, week.ImportsFailed); Assert.Equal(1, week.ImportsCancelled);
        var otherUsage = await service.UsageAsync(owner.Id, other.Id, default); Assert.Equal(1, otherUsage.CurrentLists); Assert.Equal(0, otherUsage.ActiveSessions);
        Assert.Equal(1, otherUsage.Windows.Single(w => w.Days == 7).ImportsCompleted);
        Assert.Equal(1, otherUsage.SavedItemRecords);
    }

    [PostgreSqlFact]
    public async Task Administration_requires_admin_and_revokes_sessions_with_audited_review()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var db = PersistenceScope.Context();
        var admin = TestAccount(); var user = TestAccount();
        db.AddRange(admin, user); await db.SaveChangesAsync();
        var adminToken = new string('b', 64); var userToken = new string('c', 64);
        db.UserSessions.AddRange(Session(admin.Id, adminToken), Session(user.Id, userToken)); await db.SaveChangesAsync();
        try {
            await using var app = new ContributionTestApp(admin.Id);
            using var client = app.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/accounts")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/accounts")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            client.DefaultRequestHeaders.Add("X-MyShoppingList-Request", "1");
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/accounts")).StatusCode);
            var update = new AdminAccountUpdate(true, true, false, "Repeated invalid submissions reviewed", user.UpdatedDate);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/admin/accounts/{user.Id}", update)).StatusCode);
            db.ChangeTracker.Clear();
            var saved = await db.UserAccounts.SingleAsync(a => a.Id == user.Id);
            Assert.True(saved.IsPaid); Assert.True(saved.ContributionBlocked); Assert.False(saved.IsActive);
            Assert.True(await db.UserSessions.Where(s => s.UserAccountId == user.Id).AllAsync(s => s.RevokedDate != null));
            Assert.Equal(1, await db.AccountAdminAudits.CountAsync(a => a.AccountId == user.Id));
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/admin/accounts/{user.Id}", update)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/admin/accounts/{user.Id}", update with { IsActive = true, ExpectedUpdatedDate = saved.UpdatedDate, Reason = "Restore shopping access" })).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        } finally {
            db.ChangeTracker.Clear(); await db.AccountAdminAudits.Where(a => a.AccountId == user.Id).ExecuteDeleteAsync();
            await db.UserAccounts.Where(a => a.Id == user.Id || a.Id == admin.Id).ExecuteDeleteAsync();
        }
    }
    internal static UserAccount TestAccount() => new() { Email = Guid.NewGuid() + "@example.test", DisplayName = "Admin test",
        PasswordHash = "test", PasswordSalt = "test", CreatedDate = DateTime.UtcNow, UpdatedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
    private static UserSession Session(long account, string token) => new() { UserAccountId = account, TokenHash = SessionToken.Hash(token),
        CreatedDate = DateTime.UtcNow, ExpiresDate = DateTime.UtcNow.AddHours(1) };
}

internal sealed class ContributionTestApp(long admin = -1) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services => {
            services.PostConfigure<AdminOptions>(o => o.AccountIds = [admin]);
            services.PostConfigure<ProductImportOptions>(o => o.Enabled = false);
            services.RemoveAll<DbContextOptions<MyShoppingListDbContext>>();
            services.AddDbContext<MyShoppingListDbContext>(o => o.UseNpgsql(Environment.GetEnvironmentVariable("MYSHOPPINGLIST_TEST_CONNECTION")!));
        });
    }
}
