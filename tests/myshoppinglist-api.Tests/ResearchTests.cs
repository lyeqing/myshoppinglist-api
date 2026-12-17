using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Mcp;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Security;
using myshoppinglist_api.Services;
using Npgsql;
using MatchType = myshoppinglist_api.Models.MatchType;

namespace myshoppinglist_api.Tests;

[Collection("Import worker database")]
public sealed class ResearchTests
{
    private static readonly System.Text.Json.JsonSerializerOptions PlanJson = new(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    // Synthetic evidence: these are fixtures, never actual advertised retailer prices.
    internal static ResearchSubmission Submission() => new(Guid.NewGuid(), "Choose Kleenex toilet tissue", ResearchWorkflow.Version,
        [new("kleenex-1", "coles", "https://www.coles.com.au/product/kleenex-tissue-12345",
            new() { Name = "Kleenex tissue 12 rolls", Brand = "Kleenex", PackQuantity = 12 },
            "Synthetic fixture: 12 rolls, 180 sheets per roll, 3 ply; reported AUD 10.", DateTimeOffset.UtcNow.AddMinutes(-2),
            10, Tissue: new(12, 180, 3, 100, 100))]);

    [PostgreSqlFact]
    public async Task Priced_mcp_adds_keep_the_quoted_pack_prices_and_replay_receipts()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var client = app.Client();
        var session = await Register(client);
        var account = session.Account.Id;
        var list = session.ShoppingListId!.Value;
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var research = scope.ServiceProvider.GetRequiredService<ResearchService>();
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, account.ToString()), new Claim("scope", AiScopes.ListsWrite)], "fixture")) } };
        var tool = new ShoppingListWriteTools(new(db, app.Clock), new(db, app.Clock), new(db, app.Clock),
            new(db, app.Clock), db, context, app.Clock, research);
        foreach (var (name, price, count, code) in new[] { ("La Espanola Extra Virgin Olive Oil 1L", 13m, 2, 12341),
            ("My Eco Bag Compostable Kitchen Bin Liner Medium 22 Pack", 6.50m, 1, 12342) })
        {
            var report = new ResearchCandidateInput("fixture", "coles", $"https://www.coles.com.au/product/fixture-{code}",
                new() { Name = name }, $"Synthetic {name} AUD {price}", app.Clock.GetUtcNow().AddMinutes(-1), price);
            var saved = await research.SubmitAsync(account, new(Guid.NewGuid(), name, ResearchWorkflow.Version, [report]), default);
            var candidate = Assert.Single((await research.ReviewAsync(account, Guid.Parse(saved.ResearchJobId!), default)).Candidates);
            var uuid = Guid.NewGuid().ToString();
            Task<McpMutationResult> Add() => tool.AddProductToListAsync(uuid, list.ToString(), quantity: count, candidateId: candidate.Id.ToString());
            var receipt = await Add();
            Assert.Equal(price, receipt.PriceOutcome?.Price);
            Assert.Equal("Coles", receipt.PriceOutcome?.Retailer);
            Assert.True((await Add()).Replayed);
        }
        var detail = await new InStoreShoppingService(db, app.Clock, new()).DetailAsync(account, list, default);
        Assert.Equal(2, detail!.RemainingCount);
        Assert.Equal(32.50m, detail.SplitSubtotal);
    }

    [PostgreSqlFact]
    public async Task Repair_keeps_the_line_and_replays_the_price_without_changing_other_lists()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var client = app.Client();
        var session = await Register(client);
        var account = session.Account.Id;
        var list = session.ShoppingListId!.Value;
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ResearchService>();
        var library = scope.ServiceProvider.GetRequiredService<ProductLibraryService>();
        var input = Submission();
        var line = await library.AddGenericAsync(account, list, input.Candidates[0].Identity.Name, 2, default);
        var second = await new ShoppingListService(db, app.Clock).CreateAsync(account, new("Other list"), null, default);
        var other = await library.AddGenericAsync(account, second.Id, input.Candidates[0].Identity.Name, 1, default);
        var original = await db.ShoppingListProducts.SingleAsync(i => i.Id == line.ItemId);
        original.Notes = "Keep this note";
        await db.SaveChangesAsync();
        await db.Entry(original).ReloadAsync();
        var before = await new InStoreShoppingService(db, app.Clock, new()).DetailAsync(account, list, default);
        Assert.True(Assert.Single(before!.Items).CanRepairPrice);
        var saved = await service.SubmitAsync(account, input, default);
        var candidate = Assert.Single((await service.ReviewAsync(account, Guid.Parse(saved.ResearchJobId!), default)).Candidates);
        var request = new ResearchSelection(Guid.NewGuid(), candidate.Id, list, 2, line.ItemId, original.UpdatedDate);
        await Assert.ThrowsAsync<UserImportException>(() => service.SelectAsync(account,
            request with { ExpectedUpdatedAt = original.UpdatedDate.AddSeconds(-1) }, default));
        var unrelated = await library.AddGenericAsync(account, list, "Different product 750ml", 2, default);
        var wrong = await db.ShoppingListProducts.AsNoTracking().SingleAsync(i => i.Id == unrelated.ItemId);
        await Assert.ThrowsAsync<UserImportException>(() => service.SelectAsync(account, request with {
            RequestId = Guid.NewGuid(), ExistingItemId = wrong.Id, ExpectedUpdatedAt = wrong.UpdatedDate }, default));
        Assert.Null((await db.ResearchCandidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).SelectedProductId);
        var result = await service.SelectAsync(account, request, default);
        Assert.Equal("repaired", result.Status);
        Assert.Equal("ai_report_saved", result.PriceOutcome?.Status);
        Assert.Equal(10m, result.PriceOutcome?.Price);
        Assert.Equal(2, result.Quantity);
        Assert.True((await service.SelectAsync(account, request, default)).Replayed);
        await Assert.ThrowsAsync<McpException>(() => service.SelectAsync(account, request with { Quantity = 3 }, default));
        Assert.Equal(2, await db.ShoppingListProducts.CountAsync(i => i.ShoppingListId == list));
        var repaired = await db.ShoppingListProducts.SingleAsync(i => i.Id == line.ItemId);
        Assert.Equal(line.ItemId, repaired.Id);
        Assert.Equal("Keep this note", repaired.Notes);
        Assert.NotEqual(original.ProductId, repaired.ProductId);
        Assert.Equal(original.ProductId, (await db.ShoppingListProducts.SingleAsync(i => i.Id == other.ItemId)).ProductId);
        var prices = await new SavedPriceReader(db, app.Clock).ReadAsync(account, [repaired.ProductId], default);
        Assert.Equal(10m, Assert.Single(prices[repaired.ProductId]).Price);
        var detail = await new InStoreShoppingService(db, app.Clock, new CatalogueFreshnessService()).DetailAsync(account, list, default);
        Assert.Equal(20m, detail!.SplitSubtotal);
    }

    [Fact]
    public void Instructions_clock_is_scoped_utc_and_sampled_on_every_call()
    {
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), new Claim("scope", AiScopes.ListsRead)], "fixture")) } };
        var clock = new AccountSecurityTests.SecurityClock { Now = new DateTimeOffset(2026, 12, 14, 12, 30, 0, TimeSpan.FromHours(10.5)) };
        var tool = new ResearchReadTools(null!, null!, null!, null!, context, clock);
        var first = System.Text.Json.JsonSerializer.SerializeToElement(tool.Instructions(), PlanJson).GetProperty("serverTimeUtc").GetDateTimeOffset();
        Assert.Equal(clock.Now.ToUniversalTime(), first);
        Assert.Equal(TimeSpan.Zero, first.Offset);
        clock.Now += TimeSpan.FromMinutes(2);
        var next = System.Text.Json.JsonSerializer.SerializeToElement(tool.Instructions(), PlanJson).GetProperty("serverTimeUtc").GetDateTimeOffset();
        Assert.Equal(clock.Now.ToUniversalTime(), next);
        Assert.True(next > first);
        context.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "fixture"));
        Assert.Equal("insufficient_scope", Assert.Throws<McpException>(() => tool.Instructions()).Message);
    }

    [PostgreSqlFact]
    public async Task Refresh_preference_migration_defaults_off_preserves_accounts_and_requires_disabled_rollback()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync(latest: false);
        var migrator = f.Db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261213011147_AddShoppingListGroupChoices");
        await f.Db.Database.ExecuteSqlRawAsync("""INSERT INTO "UserAccounts" ("DisplayName","Email","PasswordHash","PasswordSalt","IsTrial","IsActive","IsPaid","CreatedDate","UpdatedDate","ContributionBlocked") VALUES ('Retained migration fixture','migration-refresh@example.test','fixture','fixture',false,true,false,now(),now(),false)""");
        await f.Db.Database.MigrateAsync();
        Assert.False((await f.Db.UserAccounts.AsNoTracking().SingleAsync()).AutoRefreshAiPrices);
        Assert.False(f.Db.Database.HasPendingModelChanges());
        await f.Db.UserAccounts.ExecuteUpdateAsync(a => a.SetProperty(x => x.AutoRefreshAiPrices, true));
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261213011147_AddShoppingListGroupChoices"));
        Assert.Equal("Retained migration fixture", (await f.Db.UserAccounts.AsNoTracking().SingleAsync()).DisplayName);
        await f.Db.UserAccounts.ExecuteUpdateAsync(a => a.SetProperty(x => x.AutoRefreshAiPrices, false));
        await migrator.MigrateAsync("20261213011147_AddShoppingListGroupChoices");
        await f.Db.Database.MigrateAsync();
        Assert.False((await f.Db.UserAccounts.AsNoTracking().SingleAsync()).AutoRefreshAiPrices);
    }

    [Theory]
    [InlineData("")]
    [InlineData("research.write")]
    [InlineData("lists.read")]
    public async Task Refresh_tool_requires_both_price_write_and_list_read_scopes(string scopes)
    {
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), new Claim("scope", scopes)], "fixture")) } };
        var tool = new ResearchWriteTools(null!, context);
        var error = await Assert.ThrowsAsync<McpException>(() => tool.ApplyPriceRefresh(new(Guid.NewGuid(), 1, 1, Guid.NewGuid(), null), default));
        Assert.Equal("insufficient_scope", error.Message);
    }

    [PostgreSqlFact]
    public async Task Refresh_saves_new_evidence_without_adding_items_and_enforces_opt_in_revision_identity_and_retries()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var owner = app.Client(); var account = await Register(owner);
        var initial = Submission();
        initial = initial with { Candidates = [initial.Candidates[0] with { Identity = initial.Candidates[0].Identity with { GTIN = "4006381333931" } }] };
        var submitted = await Post<McpMutationResult>(owner, "/api/research", initial);
        var review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{submitted.ResearchJobId}"))!;
        await Post<McpMutationResult>(owner, "/api/research/select", new ResearchSelection(Guid.NewGuid(), review.Candidates.Single().Id, account.ShoppingListId!.Value, 3));
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ResearchService>();
        Assert.Empty(await service.RefreshTasksAsync(account.Account.Id, account.ShoppingListId.Value, 20, default));
        var before = await db.ShoppingListProducts.AsNoTracking().SingleAsync();
        app.Clock.Now += TimeSpan.FromHours(25);
        var task = Assert.Single(await service.RefreshTasksAsync(account.Account.Id, account.ShoppingListId.Value, 20, default));
        Assert.Equal(10, task.PreviousPrice); Assert.Equal("stale_or_promotional_price", task.Reason);
        Assert.Equal(initial.Candidates[0].Url, task.Url);
        var failed = initial with { RequestId = Guid.NewGuid(), Candidates = [], Issues = [new("coles", "retailer_inaccessible", "Synthetic blocked-source fixture; no new price observed.")] };
        var failedJob = await Post<McpMutationResult>(owner, "/api/research", failed);
        var failedReview = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{failedJob.ResearchJobId}"))!;
        Assert.Empty(failedReview.Candidates);
        Assert.Equal("retailer_inaccessible", Assert.Single(failedReview.Issues).Code);
        var retainedReports = await ResearchService.ReadSelectedReportsAsync(db, account.Account.Id, [before.ProductId], default);
        Assert.Equal(task.LastObservedAt, Assert.Single(retainedReports[before.ProductId]).ReportedAt.UtcDateTime);
        var afterFailure = await db.ShoppingListProducts.AsNoTracking().SingleAsync();
        Assert.Equal(before.UpdatedDate, afterFailure.UpdatedDate);
        Assert.Equal(before.Quantity, afterFailure.Quantity);
        var replacement = initial with { RequestId = Guid.NewGuid(), Candidates = [initial.Candidates[0] with {
            RelatedProductId = before.ProductId, Match = "exact", Price = task.PreviousPrice, ObservedAt = app.Clock.Now }] };
        var nextJob = await Post<McpMutationResult>(owner, "/api/research", replacement);
        var next = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{nextJob.ResearchJobId}"))!.Candidates.Single();
        var wrong = replacement with { RequestId = Guid.NewGuid(), Candidates = [replacement.Candidates[0] with { Url = "https://www.coles.com.au/product/other-tissue-56789" }] };
        var wrongJob = await Post<McpMutationResult>(owner, "/api/research", wrong);
        var wrongCandidate = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{wrongJob.ResearchJobId}"))!.Candidates.Single();
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(account.Account.Id,
            new(Guid.NewGuid(), account.ShoppingListId.Value, long.Parse(task.MappingId), wrongCandidate.Id, task.LastObservedAt), default));
        var request = new ResearchPriceRefresh(Guid.NewGuid(), account.ShoppingListId.Value, long.Parse(task.MappingId), next.Id,
            new DateTimeOffset(DateTime.SpecifyKind(task.LastObservedAt!.Value, DateTimeKind.Utc)), Automatic: true);
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(account.Account.Id, request, default));
        await db.UserAccounts.Where(a => a.Id == account.Account.Id).ExecuteUpdateAsync(a => a.SetProperty(x => x.AutoRefreshAiPrices, true));
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, account.Account.Id.ToString()), new Claim("scope", AiScopes.ListsRead)], "fixture")) } };
        var readTool = new ResearchReadTools(service, scope.ServiceProvider.GetRequiredService<ShoppingListService>(),
            scope.ServiceProvider.GetRequiredService<CurrentListService>(), scope.ServiceProvider.GetRequiredService<ShoppingPreferencesService>(), context, app.Clock);
        var shoppingContext = System.Text.Json.JsonSerializer.SerializeToElement(await readTool.Context(default), PlanJson);
        Assert.True(shoppingContext.GetProperty("priceRefresh").GetProperty("automatic").GetBoolean());
        Assert.Equal(ResearchWorkflow.AutomaticRefreshInstruction, shoppingContext.GetProperty("priceRefresh").GetProperty("instruction").GetString());
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(account.Account.Id,
            request with { RequestId = Guid.NewGuid(), ExpectedObservedAt = null }, default));
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(account.Account.Id,
            request with { RequestId = Guid.NewGuid(), LocationId = 123 }, default));
        var refreshed = await service.ApplyPriceRefreshAsync(account.Account.Id, request, default);
        Assert.Equal("price_refreshed", refreshed.Status);
        Assert.True((await service.ApplyPriceRefreshAsync(account.Account.Id, request, default)).Replayed);
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(account.Account.Id, request with { RequestId = Guid.NewGuid() }, default));
        var after = await db.ShoppingListProducts.AsNoTracking().SingleAsync();
        Assert.Equal(before.Id, after.Id); Assert.Equal(3, after.Quantity);
        Assert.Equal(before.ResearchGroupId, after.ResearchGroupId); Assert.Equal(before.IsGroupChoice, after.IsGroupChoice);
        Assert.Empty(await service.RefreshTasksAsync(account.Account.Id, account.ShoppingListId.Value, 20, default));
        var reports = await ResearchService.ReadSelectedReportsAsync(db, account.Account.Id, [before.ProductId], default);
        Assert.Equal(task.PreviousPrice, Assert.Single(reports[before.ProductId]).ReportedPrice);
        Assert.Equal(3, await db.ResearchCandidates.CountAsync());
        Assert.Empty(await db.ShopProductPrices.ToArrayAsync());
        using var stranger = app.Client(); var other = await Register(stranger);
        await Assert.ThrowsAsync<UserImportException>(() => service.ApplyPriceRefreshAsync(other.Account.Id, request with { RequestId = Guid.NewGuid(), Automatic = false }, default));
    }

    [PostgreSqlFact]
    public async Task Blocked_page_delays_only_its_owned_mapping_and_legacy_outages_delay_the_retailer()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var owner = app.Client();
        using var stranger = app.Client();
        var account = await Register(owner);
        var other = await Register(stranger);
        var id = account.Account.Id;
        var list = account.ShoppingListId!.Value;
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ResearchService>();
        var initial = Submission();
        var milk = initial.Candidates[0] with { Key = "milk", Url = "https://www.coles.com.au/product/milk-67890",
            Identity = new() { Name = "Milk 2L", PackSize = 2000, PackUnit = "mL" }, Tissue = null,
            Evidence = "Synthetic fixture: Milk 2L, AUD 4.", Price = 4 };
        var saved = await service.SubmitAsync(id, initial with { Candidates = [initial.Candidates[0], milk] }, default);
        var review = await service.ReviewAsync(id, Guid.Parse(saved.ResearchJobId!), default);
        foreach (var candidate in review.Candidates)
            await service.SelectAsync(id, new(Guid.NewGuid(), candidate.Id, list, 1), default);
        app.Clock.Now += TimeSpan.FromHours(25);
        var tasks = await service.RefreshTasksAsync(id, list, 20, default);
        Assert.Equal(2, tasks.Length);
        var blocked = tasks.Single(t => t.Url != milk.Url);
        var issue = new ResearchIssueInput("coles", "retailer_inaccessible", "Page inaccessible", long.Parse(blocked.MappingId));
        var failure = initial with { RequestId = Guid.NewGuid(), Candidates = [], Issues = [issue] };
        await Assert.ThrowsAsync<ResearchValidationException>(() => service.SubmitAsync(other.Account.Id, failure, default));
        await Assert.ThrowsAsync<ResearchValidationException>(() => service.SubmitAsync(id,
            failure with { Issues = [issue with { Retailer = "aldi" }] }, default));
        await service.SubmitAsync(id, failure, default);
        Assert.True((await service.SubmitAsync(id, failure, default)).Replayed);
        Assert.Equal(milk.Url, Assert.Single(await service.RefreshTasksAsync(id, list, 1, default)).Url);
        var outage = failure with { RequestId = Guid.NewGuid(), WorkflowVersion = ResearchWorkflow.PreviousVersion,
            Issues = [issue with { MappingId = null }] };
        Assert.DoesNotContain("mappingId", System.Text.Json.JsonSerializer.Serialize(outage, PlanJson));
        await service.SubmitAsync(id, outage, default);
        Assert.Empty(await service.RefreshTasksAsync(id, list, 20, default));
        app.Clock.Now += TimeSpan.FromHours(7);
        Assert.Equal(tasks, await service.RefreshTasksAsync(id, list, 20, default));
    }

    [Theory]
    [InlineData("lists.read research.write")]
    [InlineData("lists.read research.read")]
    [InlineData("research.write research.read")]
    public async Task Batch_requires_all_three_scopes(string scopes)
    {
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1"), new Claim("scope", scopes)], "fixture")) } };
        var tool = new ResearchWriteTools(null!, context);
        var error = await Assert.ThrowsAsync<McpException>(() => tool.RefreshSavedPrices(new(Guid.NewGuid(), 1, true, []), default));
        Assert.Equal("insufficient_scope", error.Message);
    }

    [PostgreSqlFact]
    public async Task Saved_price_batch_is_scoped_partial_revision_checked_and_replayable()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var owner = app.Client();
        using var stranger = app.Client();
        var account = await Register(owner);
        var other = await Register(stranger);
        var id = account.Account.Id;
        var list = account.ShoppingListId!.Value;
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ResearchService>();
        var initial = Submission();
        var milk = initial.Candidates[0] with { Key = "milk", Url = "https://www.coles.com.au/product/milk-67890",
            Identity = new() { Name = "Milk 2L", PackSize = 2000, PackUnit = "mL" }, Tissue = null,
            Evidence = "Synthetic fixture: Milk 2L, AUD 4.", Price = 4 };
        var saved = await service.SubmitAsync(id, initial with { Candidates = [initial.Candidates[0], milk] }, default);
        var review = await service.ReviewAsync(id, Guid.Parse(saved.ResearchJobId!), default);
        foreach (var candidate in review.Candidates)
            await service.SelectAsync(id, new(Guid.NewGuid(), candidate.Id, list, 1), default);
        app.Clock.Now += TimeSpan.FromHours(25);
        var tasks = await service.RefreshTasksAsync(id, list, 20, default);
        Assert.Equal(2, tasks.Length);
        var target = tasks.Single(t => t.Url == milk.Url);
        var tissue = tasks.Single(t => t.Url != milk.Url);
        Assert.Equal("67890", target.ProductCode);
        var observed = new SavedPriceObservation(long.Parse(target.MappingId), target.Url, milk.Evidence,
            target.LastObservedAt, "Milk 2L", 4, app.Clock.Now, 2, "L");
        var missing = new SavedPriceObservation(long.Parse(tissue.MappingId), tissue.Url, "Synthetic unavailable",
            tissue.LastObservedAt, Issue: "price_unavailable");
        var batch = new SavedPriceBatch(Guid.NewGuid(), list, true, [observed, missing]);
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        await Assert.ThrowsAsync<UserImportException>(() => service.RefreshSavedPricesAsync(id, batch, default));
        await Assert.ThrowsAsync<UserImportException>(() => service.RefreshSavedPricesAsync(other.Account.Id, batch with { Automatic = false }, default));
        await Assert.ThrowsAsync<ResearchValidationException>(() => service.RefreshSavedPricesAsync(id, batch with { Observations = [observed, observed] }, default));
        await db.UserAccounts.Where(a => a.Id == id).ExecuteUpdateAsync(a => a.SetProperty(x => x.AutoRefreshAiPrices, true));
        async Task<string> Attempt(SavedPriceObservation input)
        {
            var result = await service.RefreshSavedPricesAsync(id, batch with { RequestId = Guid.NewGuid(), Observations = [input] }, default);
            return Assert.Single(result.Results!).Status;
        }
        Assert.Equal("source_mismatch", await Attempt(observed with { Url = tissue.Url }));
        Assert.Equal("location_mismatch", await Attempt(observed with { LocationId = 123 }));
        Assert.Equal("fresh_observation_required", await Attempt(observed with { ObservedAt = app.Clock.Now.AddHours(-1) }));
        Assert.Equal("identity_ambiguous", await Attempt(observed with { Name = "Other product" }));
        Assert.Equal(2, await db.ResearchCandidates.CountAsync());
        var savedBatch = await service.RefreshSavedPricesAsync(id, batch, default);
        Assert.Equal("partial", savedBatch.Status);
        Assert.Equal(1, savedBatch.Refreshed);
        Assert.Equal(1, savedBatch.Failed);
        Assert.False(savedBatch.Results![0].PriceChanged);
        Assert.Equal("price_unavailable", savedBatch.Results[1].Status);
        var replay = await service.RefreshSavedPricesAsync(id, batch, default);
        Assert.True(replay.Replayed);
        Assert.Equal(savedBatch.Results, replay.Results);
        await Assert.ThrowsAsync<McpException>(() => service.RefreshSavedPricesAsync(id, batch with { Observations = [missing] }, default));
        Assert.Equal("revision_conflict", await Attempt(observed));
        Assert.Equal(3, await db.ResearchCandidates.CountAsync());
        Assert.Equal(tissue, Assert.Single(await service.RefreshTasksAsync(id, list, 20, default)));
        Assert.Equal("retailer_inaccessible", await Attempt(missing with { Issue = "retailer_inaccessible" }));
        Assert.Empty(await service.RefreshTasksAsync(id, list, 20, default));
        Assert.Equal(2, await db.ShoppingListProducts.CountAsync());
        Assert.Empty(await db.ShopProductPrices.ToArrayAsync());
    }

    [Fact]
    public void Instructions_publish_supported_issue_codes_and_a_valid_example()
    {
        var json = System.Text.Json.JsonSerializer.SerializeToElement(ResearchWorkflow.Instructions(DateTimeOffset.UtcNow), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(ResearchWorkflow.IssueCodes, json.GetProperty("supportedIssueCodes").EnumerateArray().Select(x => x.GetString()!));
        Assert.Contains(json.GetProperty("fallbackResponseFormat").GetProperty("issues")[0].GetProperty("code").GetString(), ResearchWorkflow.IssueCodes);
        Assert.Equal(1000, json.GetProperty("maxIssueDetailLength").GetInt32());
    }

    [PostgreSqlFact]
    public async Task Invalid_issue_returns_safe_guidance_without_persisting_and_corrected_submission_succeeds()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory(); using var owner = app.Client();
        await Register(owner);
        var request = Submission() with { Issues = [new("woolworths", "invented-private-code", "Private source evidence")] };
        var response = await owner.PostAsJsonAsync("/api/research", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("issues[0].code", error.GetProperty("field").GetString());
        Assert.Contains("price_unavailable", error.GetProperty("title").GetString());
        Assert.DoesNotContain("Private source", error.ToString());
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
            Assert.Empty(await db.ResearchJobs.ToArrayAsync());
            Assert.Empty(await db.ResearchCandidates.ToArrayAsync());
            Assert.Empty(await db.McpMutationReceipts.ToArrayAsync());
        }
        var corrected = request with { RequestId = Guid.NewGuid(), Issues = [new("woolworths", "price_unavailable", "No price shown.")] };
        var receipt = await Post<McpMutationResult>(owner, "/api/research", corrected);
        Assert.True((await Post<McpMutationResult>(owner, "/api/research", corrected)).Replayed);
        var review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{receipt.ResearchJobId}"))!;
        Assert.Equal("AcceptedUnverified", Assert.Single(review.Candidates).Validation);
        Assert.Contains(review.Issues, x => x.Code == "price_unavailable");
    }

    public static IEnumerable<object[]> GroceryExamples()
    {
        yield return ["Milk 2L", 2000m, "mL", 4m, 0.2m];
        yield return ["Rice 1kg", 1000m, "g", 3m, 0.3m];
        yield return ["Eggs dozen", 12m, "each", 6m, null!];
        yield return ["Apples loose", 1m, "each", 1m, null!];
        yield return ["Detergent 1L", 1000m, "mL", 5m, 0.5m];
        yield return ["Pasta 500g", 500m, "g", 2m, 0.4m];
    }

    [Theory]
    [MemberData(nameof(GroceryExamples))]
    public void Unit_costs_use_dimensions_and_preserve_unknown_basis(string name, decimal size, string unit, decimal price, decimal? expected)
    {
        var input = Submission().Candidates[0] with { Identity = new() { Name = name, PackSize = size, PackUnit = unit }, Tissue = null, Price = price };
        Assert.Equal(expected, ResearchEvidenceValidator.UnitPrice(input).Value);
    }

    [Theory]
    [InlineData("url")]
    [InlineData("retailer")]
    [InlineData("future")]
    [InlineData("negative")]
    [InlineData("currency")]
    [InlineData("gtin")]
    [InlineData("evidence")]
    [InlineData("location")]
    [InlineData("tissue")]
    [InlineData("precision")]
    public void Untrusted_reports_reject_invalid_evidence(string kind)
    {
        var input = Submission().Candidates[0];
        input = kind switch
        {
            "url" => input with { Url = "http://127.0.0.1/private" },
            "retailer" => input with { Retailer = "woolworths" },
            "future" => input with { ObservedAt = DateTimeOffset.UtcNow.AddHours(1) },
            "negative" => input with { Price = -1 },
            "currency" => input with { Currency = "USD" },
            "gtin" => input with { Identity = input.Identity with { GTIN = "12345678" } },
            "evidence" => input with { Evidence = "" },
            "location" => input with { PriceScope = "StoreSpecific" },
            "precision" => input with { Identity = input.Identity with { PackSize = 0.00000000000000000000001m, PackUnit = "g" } },
            _ => input with { Tissue = new(0, 200, 3) }
        };
        var validator = new ResearchEvidenceValidator(new(new RetailerCatalog()), new(), TimeProvider.System);
        Assert.NotEmpty(validator.Validate(input));
    }

    [Fact]
    public void Research_identifiers_round_trip_without_javascript_number_precision_loss()
    {
        const long id = 9007199254740993;
        var report = Submission().Candidates[0] with { RelatedProductId = id, ShopLocationId = id };
        var json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("9007199254740993", document.RootElement.GetProperty("relatedProductId").GetString());
        Assert.Equal(id, System.Text.Json.JsonSerializer.Deserialize<ResearchCandidateInput>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.ShopLocationId);
    }

    [Fact]
    public async Task Mcp_research_writes_reject_missing_scope_before_using_a_service()
    {
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([
            new(ClaimTypes.NameIdentifier, "1"), new("scope", "lists.read lists.write")], "test")) } };
        var tools = new ResearchWriteTools(null!, http);
        Assert.Equal("insufficient_scope", (await Assert.ThrowsAsync<McpException>(() => tools.Submit(Submission(), default))).Message);
    }

    [PostgreSqlFact]
    public async Task Partial_research_selection_retry_issues_and_isolation_work_without_prices_or_extension()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var owner = app.Client(); using var other = app.Client(); using var anonymous = app.Client();
        var first = await Register(owner); var second = await Register(other);
        other.DefaultRequestHeaders.Add("X-MyShoppingList-Account", first.Account.Id.ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync("/api/research", Submission())).StatusCode);
        other.DefaultRequestHeaders.Remove("X-MyShoppingList-Account");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/research")).StatusCode);
        var request = Submission();
        request = request with { Candidates = [request.Candidates[0], request.Candidates[0] with { Key = "bad", Url = "https://www.coles.com.au/product/invalid-9999", Price = -10 }],
            Issues = [new("woolworths", "retailer_inaccessible", "Synthetic blocked retailer fixture.")] };
        var receipt = await Post<McpMutationResult>(owner, "/api/research", request);
        var id = Guid.Parse(receipt.ResearchJobId!);
        Assert.True((await Post<McpMutationResult>(owner, "/api/research", request)).Replayed);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/research", request with { Query = "Changed inputs" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/research/{id}")).StatusCode);
        var review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{id}"))!;
        Assert.Equal("PartiallyCompleted", review.Status);
        Assert.Single(review.Candidates, c => c.Validation == "Rejected");
        var candidate = Assert.Single(review.Candidates, c => c.Validation == "AcceptedUnverified");
        Assert.Null(candidate.WebsiteVerification); // AI acceptance alone never creates independent evidence.
        Assert.Equal(decimal.Round(10m / 2160m * 100, 4), candidate.ComparableUnitPrice);
        Assert.Empty((await owner.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{first.ShoppingListId}/items"))!.Items);
        var choice = new ResearchSelection(Guid.NewGuid(), candidate.Id, first.ShoppingListId!.Value, 3);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync("/api/research/select", choice with { RequestId = Guid.NewGuid(), ListId = second.ShoppingListId!.Value })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync("/api/research/select", choice with { RequestId = Guid.NewGuid(), ListId = second.ShoppingListId!.Value })).StatusCode);
        var selected = await Post<McpMutationResult>(owner, "/api/research/select", choice);
        Assert.Equal("added", selected.Status);
        Assert.Equal("ai_report_saved", selected.PriceOutcome?.Status);
        Assert.Equal(10m, selected.PriceOutcome?.Price);
        Assert.True(selected.PriceOutcome?.Selected);
        Assert.False(selected.PriceOutcome?.Verified);
        Assert.True((await Post<McpMutationResult>(owner, "/api/research/select", choice)).Replayed);
        var item = Assert.Single((await owner.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{first.ShoppingListId}/items"))!.Items);
        Assert.Equal(3, item.Quantity);
        var again = await Post<McpMutationResult>(owner, "/api/research/select", choice with { RequestId = Guid.NewGuid(), Quantity = 7 });
        Assert.Equal("already_on_list", again.Status);
        Assert.Equal(3, again.Quantity);
        Assert.Equal(3, (await owner.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{first.ShoppingListId}/items"))!.Items.Single().Quantity);
        var issue = review.Issues.First();
        var update = new ResearchIssueUpdate(Guid.NewGuid(), issue.Revision, "CannotVerify", "Source cannot be verified; keep the limitation visible.");
        (await owner.PutAsJsonAsync($"/api/research/issues/{issue.Id}", update)).EnsureSuccessStatusCode();
        Assert.True((await (await owner.PutAsJsonAsync($"/api/research/issues/{issue.Id}", update)).Content.ReadFromJsonAsync<McpMutationResult>())!.Replayed);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync($"/api/research/issues/{issue.Id}", update with { RequestId = Guid.NewGuid() })).StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        Assert.Empty(await db.ShopProductPrices.ToArrayAsync()); Assert.Empty(await db.ShopProductPriceHistory.ToArrayAsync());
        Assert.Empty(await db.ExtensionTasks.ToArrayAsync()); Assert.Empty(await db.ColesExtensionTasks.ToArrayAsync());
        Assert.Equal(MatchType.UserConfirmed, (await db.ShopProducts.SingleAsync()).MatchType);
        Assert.Null((await db.ShopProducts.SingleAsync()).LastCheckedDate);
        var savedProduct = await db.Products.SingleAsync();
        savedProduct.GTIN = "4006381333931";
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var conflict = Submission();
        conflict = conflict with { Candidates = [conflict.Candidates[0] with { Identity = conflict.Candidates[0].Identity with { Brand = "Different brand", GTIN = "4006381333931" } }] };
        var conflictingJob = await Post<McpMutationResult>(owner, "/api/research", conflict);
        var conflictingCandidate = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{conflictingJob.ResearchJobId}"))!.Candidates.Single();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/research/select", new ResearchSelection(Guid.NewGuid(), conflictingCandidate.Id, first.ShoppingListId.Value, 1))).StatusCode);
        Assert.Equal("Kleenex", (await db.Products.AsNoTracking().SingleAsync()).Brand);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        var tasks = await scope.ServiceProvider.GetRequiredService<ResearchService>().RefreshTasksAsync(first.Account.Id, first.ShoppingListId.Value, 20, default);
        Assert.Empty(tasks);
        await tx.CommitAsync();
    }

    [PostgreSqlFact]
    public async Task Selected_reports_are_private_calculation_inputs_without_overwriting_observations_or_group_choices()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory();
        using var owner = app.Client(); using var other = app.Client();
        var session = await Register(owner); await Register(other);
        var submission = Submission();
        var receipt = await Post<McpMutationResult>(owner, "/api/research", submission);
        var review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{receipt.ResearchJobId}"))!;
        var candidate = Assert.Single(review.Candidates);
        await Post<McpMutationResult>(owner, "/api/research/select", new ResearchSelection(Guid.NewGuid(), candidate.Id, session.ShoppingListId!.Value, 2));
        var path = $"/api/shopping-lists/{session.ShoppingListId}/plan";
        var plan = (await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!;
        var row = Assert.Single(plan.Items);
        var report = Assert.Single(row.ResearchReports!);
        Assert.Equal(candidate.Id, report.CandidateId); Assert.Equal(review.Id, report.ResearchJobId);
        var originalGroupId = review.Id;
        Assert.Equal(review.Id, row.ResearchGroup!.Id); Assert.Equal(submission.Query, row.ResearchGroup.Query);
        Assert.True(row.ResearchGroup.IsChosen); Assert.NotNull(row.ResearchGroup.Revision);
        Assert.Equal(submission.Query, report.ResearchQuery);
        Assert.Equal(submission.Candidates[0].Identity.Name, report.ProductName);
        Assert.Equal("12 units per package", report.PackLabel);
        Assert.Null(report.LocationName);
        Assert.Equal(10, report.ReportedPrice); Assert.Equal("AUD", report.Currency);
        Assert.Equal(submission.Candidates[0].Evidence, report.Evidence);
        Assert.Equal(submission.Candidates[0].ObservedAt, report.ReportedAt);
        Assert.Equal(submission.Candidates[0].Url, report.SourceUrl);
        Assert.Equal("Unknown", report.PriceScope); Assert.Equal("uncertain", report.Match);
        Assert.Equal(20, plan.Selected!.Subtotal); Assert.Equal(1, plan.Selected.PricedCount);
        Assert.Empty(plan.Selected.MissingItems);
        Assert.Equal(SourceType.AiResearch, Assert.Single(row.Prices).Observation!.SourceType);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        var updated = row.Item.UpdatedDate;
        app.Clock.Now += TimeSpan.FromMinutes(1);
        var newer = submission with { RequestId = Guid.NewGuid(), Candidates = [submission.Candidates[0] with {
            Price = 12, ObservedAt = submission.Candidates[0].ObservedAt.AddDays(-3), Evidence = "New report with older source evidence, still unverified." }] };
        receipt = await Post<McpMutationResult>(owner, "/api/research", newer);
        review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{receipt.ResearchJobId}"))!;
        await Post<McpMutationResult>(owner, "/api/research/select", new ResearchSelection(Guid.NewGuid(), review.Candidates.Single().Id, session.ShoppingListId.Value, 9));
        // An unselected later report must not replace the customer's selected evidence.
        await Post<McpMutationResult>(owner, "/api/research", newer with { RequestId = Guid.NewGuid(), Candidates = [newer.Candidates[0] with { Price = 99 }] });
        plan = (await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!;
        row = Assert.Single(plan.Items); report = Assert.Single(row.ResearchReports!);
        Assert.Equal(originalGroupId, row.ResearchGroup!.Id);
        Assert.Equal(12, report.ReportedPrice); Assert.Equal(newer.Candidates[0].ObservedAt, report.ReportedAt);
        Assert.Equal(2, row.Item.Quantity); Assert.Equal(updated, row.Item.UpdatedDate);
        Assert.Equal(1, plan.Selected!.PricedCount); Assert.Equal(24, plan.Selected.Subtotal);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        Assert.Empty(await db.ShopProductPrices.ToArrayAsync()); Assert.Empty(await db.ShopProductPriceHistory.ToArrayAsync());
        await db.ShopProducts.ExecuteUpdateAsync(set => set.SetProperty(mapping => mapping.IsActive, false));
        var inactive = Assert.Single((await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!.Items);
        Assert.Empty(inactive.ResearchReports!); Assert.Equal(originalGroupId, inactive.ResearchGroup!.Id);
    }

    [PostgreSqlFact]
    public async Task Report_locations_use_active_same_retailer_names_without_verifying_the_report()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory(); using var owner = app.Client();
        var session = await Register(owner);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var shop = await db.Shops.SingleAsync(s => s.Code == "coles");
        var location = new ShopLocation { ShopId = shop.Id, Name = "Marion", IsActive = true };
        db.Add(location); await db.SaveChangesAsync();
        var request = Submission();
        request = request with { Candidates = [request.Candidates[0] with { ShopLocationId = location.Id, PriceScope = "StoreSpecific" }] };
        var receipt = await Post<McpMutationResult>(owner, "/api/research", request);
        var review = (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{receipt.ResearchJobId}"))!;
        await Post<McpMutationResult>(owner, "/api/research/select", new ResearchSelection(Guid.NewGuid(), review.Candidates.Single().Id, session.ShoppingListId!.Value, 1));
        var path = $"/api/shopping-lists/{session.ShoppingListId}/plan";
        var plan = (await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!;
        Assert.Equal("Marion", Assert.Single(Assert.Single(plan.Items).ResearchReports!).LocationName);
        Assert.Equal(1, plan.Selected!.PricedCount);
        location.ShopId = (await db.Shops.SingleAsync(s => s.Code == "woolworths")).Id;
        await db.SaveChangesAsync();
        Assert.Null(Assert.Single(Assert.Single((await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!.Items).ResearchReports!).LocationName);
        location.ShopId = shop.Id; location.IsActive = false; await db.SaveChangesAsync();
        Assert.Null(Assert.Single(Assert.Single((await owner.GetFromJsonAsync<ShoppingListPlan>(path, PlanJson))!.Items).ResearchReports!).LocationName);
    }

    [PostgreSqlFact]
    public async Task No_price_results_do_not_create_products_and_missing_browser_header_is_rejected()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new AccountSecurityTests.SecurityFactory(); using var owner = app.Client();
        await Register(owner);
        var request = Submission() with { Candidates = [], Issues = [new("coles", "price_unavailable", "No reliable price found.")] };
        var result = await Post<McpMutationResult>(owner, "/api/research", request);
        Assert.Equal("Failed", (await owner.GetFromJsonAsync<ResearchReview>($"/api/research/{result.ResearchJobId}"))!.Status);
        owner.DefaultRequestHeaders.Remove(CookieRequestProtection.HeaderName);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync("/api/research", Submission())).StatusCode);
        owner.DefaultRequestHeaders.Add(CookieRequestProtection.HeaderName, "1");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/research/generic/1", new { name = (string?)null, quantity = 1 })).StatusCode);
        using var scope = app.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>().Products.ToArrayAsync());
    }

    [PostgreSqlFact]
    public async Task Migration_preserves_old_rows_enforces_owner_and_evidence_integrity_and_refuses_populated_rollback()
    {
        var original = Environment.GetEnvironmentVariable("MYSHOPPINGLIST_TEST_CONNECTION")!;
        var schema = "codex_research_migration_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(original); await connection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection)) await create.ExecuteNonQueryAsync();
        try
        {
            await using var db = new MyShoppingListDbContext(new DbContextOptionsBuilder<MyShoppingListDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(original) { SearchPath = schema, Pooling = false }.ConnectionString).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261107000000_AddPersonalRetailerComparisons");
            var account = new UserAccount { DisplayName = "Preserved fixture", Email = "migration@example.test", PasswordHash = "fixture", PasswordSalt = "fixture",
                CreatedDate = DateTime.UtcNow, UpdatedDate = DateTime.UtcNow };
            account.Id = (await db.Database.SqlQuery<long>($"""
                INSERT INTO "UserAccounts" ("DisplayName","Email","PasswordHash","PasswordSalt","IsTrial","IsActive","IsPaid","CreatedDate","UpdatedDate","CompareOnlyPreferredShops","ContributionBlocked")
                VALUES ({account.DisplayName},{account.Email},{account.PasswordHash},{account.PasswordSalt},false,true,false,{account.CreatedDate},{account.UpdatedDate},false,false) RETURNING "Id" AS "Value"
                """).ToArrayAsync()).Single();
            await db.Database.MigrateAsync();
            Assert.Equal("Preserved fixture", (await db.UserAccounts.SingleAsync()).DisplayName);
            var job = new ResearchJob { Id = Guid.NewGuid(), UserAccountId = account.Id, Query = "Retain evidence", WorkflowVersion = ResearchWorkflow.Version, CreatedAt = DateTime.UtcNow };
            db.Add(job); await db.SaveChangesAsync();
            var candidate = new ResearchCandidate { Id = Guid.NewGuid(), UserAccountId = account.Id, ResearchJobId = job.Id, Key = "fixture" };
            db.Add(candidate); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "ResearchCandidates" SET "ReportJson" = 'changed' WHERE "Id" = {candidate.Id}"""));
            db.Add(new ResearchIssue { Id = Guid.NewGuid(), UserAccountId = account.Id + 1, ResearchJobId = job.Id, Code = "foreign", Retailer = "coles" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261107000000_AddPersonalRetailerComparisons"));
            Assert.Contains("Cannot remove populated research", failure.MessageText);
            Assert.Single(await db.ResearchJobs.ToArrayAsync());
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection); await drop.ExecuteNonQueryAsync(); }
    }

    private static async Task<CurrentSessionResponse> Register(HttpClient client) => await Post<CurrentSessionResponse>(client, "/api/auth/register",
        new RegisterRequest(Guid.NewGuid() + "@example.test", "Research-Fixture-Pass9!", "Research fixture"));

    [PostgreSqlFact]
    public async Task Legacy_conversion_preserves_private_research_and_never_uses_it_as_shared_ownership()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync(); await f.SeedAsync();
        var product = new Product { UserAccountId = f.A.Id, Name = "Private research fixture", CreatedDate = f.Past, UpdatedDate = f.Past };
        f.Db.Add(product); await f.Db.SaveChangesAsync();
        var job = new ResearchJob { Id = Guid.NewGuid(), UserAccountId = f.A.Id, Query = "Preserve this private research", WorkflowVersion = ResearchWorkflow.Version, CreatedAt = f.Past };
        f.Db.Add(job); await f.Db.SaveChangesAsync();
        var candidate = new ResearchCandidate { Id = Guid.NewGuid(), ResearchJobId = job.Id, UserAccountId = f.A.Id,
            Key = "private", ReportJson = "{\"fixture\":true}", SelectedProductId = product.Id };
        f.Db.Add(candidate); await f.Db.SaveChangesAsync(); f.Db.ChangeTracker.Clear();
        var mapping = new ShopProduct { UserAccountId = f.A.Id, ProductId = product.Id,
            ShopId = (await f.Db.Shops.SingleAsync(s => s.Code == "coles")).Id,
            ProductUrl = "https://www.coles.com.au/product/private-receipt-98765", NameAtShop = product.Name,
            FirstFoundDate = f.Past, LastFoundDate = f.Past };
        f.Db.Add(mapping); await f.Db.SaveChangesAsync();
        var receipt = new WebsitePriceVerification { Id = Guid.NewGuid(), UserAccountId = f.A.Id, RequestId = Guid.NewGuid(),
            CandidateId = candidate.Id, MappingId = mapping.Id, Url = mapping.ProductUrl, InputHash = "fixture",
            CreatedAt = f.Past, CompletedAt = f.Past, ExpectedUpdatedDate = f.Past, Status = "NotComparable", ResultJson = "{\"preserve\":true}" };
        f.Db.Add(receipt); await f.Db.SaveChangesAsync(); f.Db.ChangeTracker.Clear();
        var plan = await f.Service.PreviewAsync(); Assert.Empty(plan.Conflicts);
        await f.Service.RehearseAsync(plan.PlanHash);
        var after = await f.Db.ResearchCandidates.AsNoTracking().SingleAsync();
        Assert.Equal(candidate.ReportJson, after.ReportJson); Assert.Equal(product.Id, after.SelectedProductId);
        Assert.Equal(job.Query, (await f.Db.ResearchJobs.AsNoTracking().SingleAsync()).Query);
        var preservedReceipt = await f.Db.WebsitePriceVerifications.AsNoTracking().SingleAsync();
        Assert.Equal(receipt.ResultJson, preservedReceipt.ResultJson); Assert.Equal(mapping.Id, preservedReceipt.MappingId);
        Assert.Equal("Private research fixture", (await f.Db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).Name);
        await Assert.ThrowsAsync<PostgresException>(() => f.Db.ResearchCandidates.ExecuteUpdateAsync(s => s.SetProperty(c => c.SelectedProductId, f.Source.Id)));
        await Assert.ThrowsAsync<PostgresException>(() => f.Db.ResearchCandidates.ExecuteUpdateAsync(s => s.SetProperty(c => c.SelectedProductId,
            f.Db.Products.Where(p => p.UserAccountId == f.B.Id).Select(p => (long?)p.Id).First())));
    }
    private static async Task<T> Post<T>(HttpClient client, string path, object value)
    {
        var response = await client.PostAsJsonAsync(path, value);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
