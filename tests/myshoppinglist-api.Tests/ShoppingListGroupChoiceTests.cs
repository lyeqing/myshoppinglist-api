using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Models;
using myshoppinglist_api.Services;
using Npgsql;
using MatchType = myshoppinglist_api.Models.MatchType;

namespace myshoppinglist_api.Tests;

[Collection("Import worker database")]
public sealed class ShoppingListGroupChoiceTests
{
    private static readonly Guid Group = Guid.Parse("c1da8596-f00d-4a34-8d1c-c8f99b1cc999");
    private static ShoppingListPlanningItem Row(long id, long shop, decimal? price, bool chosen = false, int quantity = 2) => new(
        new(id, 1, new(id, "Pasta " + id, "Fixture", null, 1, 500, "g", null), quantity, null, false, null, false,
            chosen ? shop : null, DateTime.UtcNow, DateTime.UtcNow),
        [new(shop, shop == 1 ? "Coles" : shop == 2 ? "Woolworths" : "ALDI", price, price.HasValue, "AI price", null, null, null)],
        ResearchGroup: new(Group, "Pasta", chosen, "version"));
    private static readonly (long Id, string Name)[] Shops = [(1, "Coles"), (2, "Woolworths"), (3, "ALDI")];

    [Fact]
    public void One_chosen_purchase_and_three_store_baskets_count_the_group_once()
    {
        var plan = ShoppingListBasketService.Summarize(1, "Weekly", [Row(1, 1, 10), Row(2, 2, 12, true), Row(3, 3, 8)], Shops);
        Assert.Equal(1, plan.GroupCount); Assert.Equal(24, plan.Selected!.Subtotal);
        Assert.Equal(new decimal[] { 20, 24, 16 }, plan.Retailers.Select(b => b.Subtotal));
        Assert.All(plan.Retailers, b => Assert.Equal(1, b.PricedCount));
    }

    [Fact]
    public void Missing_choice_does_not_hide_store_prices_and_missing_prices_never_become_zero()
    {
        var plan = ShoppingListBasketService.Summarize(1, "Weekly", [Row(1, 1, 0), Row(2, 2, null), Row(3, 3, 8)], Shops);
        Assert.Equal(1, plan.Selected!.NeedsChoiceCount); Assert.Single(plan.Selected.MissingItems);
        Assert.Equal(0, plan.Selected.PricedCount);
        Assert.Equal(1, plan.Retailers[0].PricedCount); Assert.Empty(plan.Retailers[0].MissingItems);
        Assert.Equal(0, plan.Retailers[1].PricedCount); Assert.Single(plan.Retailers[1].MissingItems);
    }

    [Fact]
    public void Store_alternatives_need_a_choice_and_use_the_chosen_package_quantity()
    {
        var plan = ShoppingListBasketService.Summarize(1, "Weekly", [Row(1, 1, 10), Row(2, 1, 12), Row(3, 3, 8, true, 3)], Shops);
        Assert.Equal(24, plan.Selected!.Subtotal);
        Assert.Equal(1, plan.Retailers[0].NeedsChoiceCount);
        Assert.Equal(0, plan.Retailers[0].PricedCount);
        Assert.Equal(24, plan.Retailers[2].Subtotal);
    }

    [Fact]
    public void Removing_a_chosen_item_does_not_silently_choose_the_remaining_alternative()
    {
        var plan = ShoppingListBasketService.Summarize(1, "Weekly", [Row(1, 1, 3)], Shops);
        Assert.Equal(1, plan.Selected!.NeedsChoiceCount); Assert.Equal(0, plan.Selected.PricedCount);
        Assert.Equal(6, plan.Retailers[0].Subtotal);
    }

    [Fact]
    public void Ai_price_is_a_calculation_input_without_creating_an_independent_observation()
    {
        var row = Row(1, 1, null, true) with { ResearchReports = [new(Guid.NewGuid(), Group, "coles",
            "https://www.coles.com.au/product/fixture-123", 3, "AUD", DateTimeOffset.UtcNow.AddDays(-2), DateTime.UtcNow,
            "Unknown", null, "uncertain", "Synthetic saved report", null, null)] };
        var prices = ShoppingListBasketService.IncludeResearchPrices([row], [(1, "Coles", "coles")]);
        var price = Assert.Single(prices[0].Prices);
        Assert.True(price.IncludedInTotal); Assert.Equal(SourceType.AiResearch, price.Observation!.SourceType);
        Assert.Equal(PriceScope.Unknown, price.Observation.PriceScope);
        Assert.Equal(6, ShoppingListBasketService.Summarize(1, "Weekly", prices, Shops).Selected!.Subtotal);
        var observed = row with { Prices = [new(1, "Coles", 4, true, "Fresh", "source", DateTime.UtcNow, null)] };
        Assert.Equal(4, Assert.Single(ShoppingListBasketService.IncludeResearchPrices([observed], [(1, "Coles", "coles")])[0].Prices).Price);
    }

    [PostgreSqlFact]
    public async Task Choices_are_persistent_owned_revisioned_and_unique_and_sources_survive()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync();
        var (account, list, job, items) = await Seed(f, false);
        var db = f.Db;
        var service = new ShoppingListGroupChoiceService(db, f.Clock);
        var revision = ShoppingListGroupChoiceService.Revision(items);
        var shop = await db.ShopProducts.Where(m => m.ProductId == items[1].ProductId).Select(m => m.ShopId).SingleAsync();
        var request = new ShoppingListGroupChoiceRequest(account.Id, job.Id, revision, shop);
        await Assert.ThrowsAsync<UserImportException>(() => service.ChooseAsync(account.Id + 1000, list.Id, items[1].Id, request, default));
        await service.ChooseAsync(account.Id, list.Id, items[1].Id, request, default);
        await service.ChooseAsync(account.Id, list.Id, items[1].Id, request, default); // same choice replay
        var plan = (await new ShoppingListService(db, f.Clock).PlanAsync(account.Id, list.Id, default))!;
        Assert.Equal(items[1].Id, Assert.Single(plan.Items, r => r.ResearchGroup!.IsChosen).Item.Id);
        Assert.Equal(8, plan.Selected!.Subtotal);
        Assert.Equal(new decimal[] { 6, 8, 10 }.Order(), plan.Retailers.Select(b => b.Subtotal).Order());
        Assert.All(plan.Items, row => Assert.Single(row.ResearchReports!));
        Assert.Empty(await db.ShopProductPrices.ToArrayAsync());
        var coles = await db.ShopProducts.Where(m => m.ProductId == items[0].ProductId).Select(m => m.ShopId).SingleAsync();
        await Assert.ThrowsAsync<UserImportException>(() => service.ChooseAsync(account.Id, list.Id, items[0].Id, request with { ShopId = coles }, default));
        await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ShoppingListProducts\" SET \"IsGroupChoice\"=true WHERE \"Id\"={items[0].Id}"));
        var detail = (await new InStoreShoppingService(db, f.Clock, new()).DetailAsync(account.Id, list.Id, default))!;
        Assert.Single(detail.Items); Assert.Equal(0, detail.PendingGroupChoiceCount);
        var mcpPrices = await new myshoppinglist_api.Mcp.SavedPriceReader(db, f.Clock).ReadAsync(account.Id, items.Select(i => i.ProductId).ToArray(), default);
        Assert.All(mcpPrices.Values, prices => Assert.Equal("AiResearch", Assert.Single(prices).Source));
        var comparison = (await new InStoreShoppingService(db, f.Clock, new()).ReadComparisonAsync(account.Id, list.Id, null, default))!;
        Assert.Equal(plan.Selected.Subtotal, comparison.Selected!.Subtotal); Assert.Equal(1, comparison.GroupCount);
    }

    [PostgreSqlFact]
    public async Task Concurrent_choices_have_one_winner()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync();
        var (account, list, job, items) = await Seed(f, false);
        var revision = ShoppingListGroupChoiceService.Revision(items);
        async Task<bool> Choose(int index)
        {
            await using var db = new myshoppinglist_api.Data.MyShoppingListDbContext(new DbContextOptionsBuilder<myshoppinglist_api.Data.MyShoppingListDbContext>().UseNpgsql(f.ConnectionString).Options);
            var shop = await db.ShopProducts.Where(m => m.ProductId == items[index].ProductId).Select(m => m.ShopId).SingleAsync();
            try { await new ShoppingListGroupChoiceService(db, f.Clock).ChooseAsync(account.Id, list.Id, items[index].Id, new(account.Id, job.Id, revision, shop), default); return true; }
            catch (UserImportException e) when (e.Status == 409) { return false; }
        }
        Assert.Single(await Task.WhenAll(Choose(0), Choose(1)), success => success);
        Assert.Single(await f.Db.ShoppingListProducts.Where(i => i.ShoppingListId == list.Id && i.IsGroupChoice).ToArrayAsync());
        await Assert.ThrowsAsync<PostgresException>(() => f.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ShoppingListProducts\" SET \"ResearchGroupId\"={Guid.NewGuid()} WHERE \"Id\"={items[2].Id}"));
    }

    [PostgreSqlFact]
    public async Task Purchasing_the_chosen_option_archives_without_removing_saved_alternatives()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync();
        var (account, list, job, items) = await Seed(f, false);
        var shop = await f.Db.ShopProducts.Where(m => m.ProductId == items[0].ProductId).Select(m => m.ShopId).SingleAsync();
        await new ShoppingListGroupChoiceService(f.Db, f.Clock).ChooseAsync(account.Id, list.Id, items[0].Id,
            new(account.Id, job.Id, ShoppingListGroupChoiceService.Revision(items), shop), default);
        var service = new ShoppingListService(f.Db, f.Clock);
        var row = Assert.Single((await service.PlanAsync(account.Id, list.Id, default))!.Items, r => r.ResearchGroup!.IsChosen);
        var result = await service.UpdateAsync(account.Id, list.Id, row.Item.Id,
            new(row.Item.Quantity, row.Item.Notes, true, false, row.Item.UpdatedDate), default);
        Assert.True(result.Item!.ListArchived);
        Assert.Equal(3, await f.Db.ShoppingListProducts.CountAsync(i => i.ShoppingListId == list.Id));
        Assert.Equal(3, await f.Db.ResearchCandidates.CountAsync());
    }

    [PostgreSqlFact]
    public async Task Migration_preserves_business_data_groups_old_options_and_blocks_populated_rollback()
    {
        await using var f = await MigrationRehearsalScope.CreateAsync(latest: false);
        await f.Db.GetService<IMigrator>().MigrateAsync("20261205114014_AddWebsitePriceVerifications");
        var (_, list, job, items) = await Seed(f, true);
        var before = await f.Db.Database.SqlQueryRaw<string>("SELECT jsonb_agg(to_jsonb(t) ORDER BY t.\"Id\")::text AS \"Value\" FROM \"ShoppingListProducts\" t").SingleAsync();
        await f.Db.Database.MigrateAsync();
        var after = await f.Db.Database.SqlQueryRaw<string>("SELECT jsonb_agg(to_jsonb(t)-'ResearchGroupId'-'IsGroupChoice' ORDER BY t.\"Id\")::text AS \"Value\" FROM \"ShoppingListProducts\" t").SingleAsync();
        Assert.Equal(before, after);
        var rows = await f.Db.ShoppingListProducts.AsNoTracking().Where(i => i.ShoppingListId == list.Id).ToArrayAsync();
        Assert.All(rows, i => { Assert.Equal(job.Id, i.ResearchGroupId); Assert.False(i.IsGroupChoice); });
        var detail = (await new InStoreShoppingService(f.Db, f.Clock, new()).DetailAsync(job.UserAccountId, list.Id, default))!;
        Assert.Empty(detail.Items); Assert.Equal(1, detail.PendingGroupChoiceCount);
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => f.Db.GetService<IMigrator>().MigrateAsync("20261205114014_AddWebsitePriceVerifications"));
        Assert.Contains("Shopping group choices exist", rollback.MessageText);
        Assert.Equal(3, await f.Db.ResearchCandidates.CountAsync());
        Assert.Empty(await f.Db.ShopProductPrices.ToArrayAsync());
    }

    private static async Task<(UserAccount Account, ShoppingList List, ResearchJob Job, ShoppingListProduct[] Items)> Seed(MigrationRehearsalScope f, bool legacy)
    {
        var db = f.Db; var now = f.Clock.Now.UtcDateTime;
        var account = new UserAccount { DisplayName = "Group fixture", Email = Guid.NewGuid()+"@example.test", PasswordHash = "fixture", PasswordSalt = "fixture", CreatedDate = now, UpdatedDate = now };
        account.Id = (await db.Database.SqlQuery<long>($"""
            INSERT INTO "UserAccounts" ("DisplayName","Email","PasswordHash","PasswordSalt","IsTrial","IsActive","IsPaid","CreatedDate","UpdatedDate","ContributionBlocked")
            VALUES ({account.DisplayName},{account.Email},{account.PasswordHash},{account.PasswordSalt},false,true,false,{now},{now},false) RETURNING "Id" AS "Value"
            """).ToArrayAsync()).Single();
        var list = new ShoppingList { UserAccountId = account.Id, Name = "Group fixture", CreatedDate = now, UpdatedDate = now };
        var job = new ResearchJob { Id = Guid.NewGuid(), UserAccountId = account.Id, Query = "Pasta", WorkflowVersion = ResearchWorkflow.Version, CreatedAt = now };
        db.AddRange(list, job); await db.SaveChangesAsync();
        var items = new List<ShoppingListProduct>();
        foreach (var (retailer, price) in new[] { ("coles", 3m), ("woolworths", 4m), ("aldi", 5m) })
        {
            var product = new Product { UserAccountId = account.Id, Name = "Pasta " + retailer, PackSize = 500, PackUnit = "g", CreatedDate = now, UpdatedDate = now };
            db.Add(product); await db.SaveChangesAsync();
            var report = new ResearchCandidateInput(retailer, retailer, $"https://www.{(retailer == "woolworths" ? "woolworths.com.au/shop/productdetails/123/fixture" : retailer == "coles" ? "coles.com.au/product/fixture-123" : "aldi.com.au/product/fixture-000000000000123456")}",
                new() { Name = product.Name, PackSize = 500, PackUnit = "g" }, "Synthetic fixture evidence", f.Clock.Now, price);
            db.Add(new ResearchCandidate { Id = Guid.NewGuid(), UserAccountId = account.Id, ResearchJobId = job.Id, Key = retailer,
                ReportJson = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                Validation = "AcceptedUnverified", IssuesJson = "[]", SelectedProductId = product.Id });
            db.Add(new ShopProduct { UserAccountId = account.Id, ProductId = product.Id, ShopId = await db.Shops.Where(s => s.Code == retailer).Select(s => s.Id).SingleAsync(),
                ProductUrl = report.Url, NameAtShop = product.Name, MatchType = MatchType.UserConfirmed, FirstFoundDate = now, LastFoundDate = now });
            await db.SaveChangesAsync();
            var item = new ShoppingListProduct { ShoppingListId = list.Id, ProductId = product.Id, Quantity = 2, Notes = "Preserve notes", AddedDate = now, UpdatedDate = now };
            if (legacy)
                item.Id = (await db.Database.SqlQuery<long>($"INSERT INTO \"ShoppingListProducts\" (\"ShoppingListId\",\"ProductId\",\"Quantity\",\"Notes\",\"IsPurchased\",\"IsHidden\",\"AddedDate\",\"UpdatedDate\") VALUES ({list.Id},{product.Id},2,'Preserve notes',false,false,{now},{now}) RETURNING \"Id\" AS \"Value\"").ToArrayAsync()).Single();
            else { item.ResearchGroupId = job.Id; db.Add(item); await db.SaveChangesAsync(); }
            items.Add(item);
        }
        db.ChangeTracker.Clear();
        return (account, list, job, items.ToArray());
    }
}
