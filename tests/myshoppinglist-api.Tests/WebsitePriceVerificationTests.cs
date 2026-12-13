using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers;
using myshoppinglist_api.Providers.Aldi;
using myshoppinglist_api.Providers.Coles;
using myshoppinglist_api.Providers.Woolworths;
using myshoppinglist_api.Providers.Http;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Security;
using myshoppinglist_api.Services;
using Npgsql;

namespace myshoppinglist_api.Tests;

[Collection("Import worker database")]
public sealed class WebsitePriceVerificationTests
{
    // All prices in this class are synthetic evidence, not retailer certification.
    internal const string Url = "https://www.coles.com.au/product/fixture-milk-12345";
    internal static JsonObject Product() => JsonNode.Parse("""
        {"@type":"Product","url":"https://www.coles.com.au/product/fixture-milk-12345","sku":"12345",
        "name":"Fixture Milk 2L","brand":{"name":"Fixture"},"gtin":"4006381333931",
        "offers":{"@type":"Offer","url":"https://www.coles.com.au/product/fixture-milk-12345","price":4,"priceCurrency":"AUD",
        "availability":"https://schema.org/InStock","availableDeliveryMethod":"http://purl.org/goodrelations/v1#DeliveryModeParcelService"}}
        """)!.AsObject();
    internal static string Html(JsonObject p) => "<html><head><script type='application/ld+json'>" + p.ToJsonString() + "</script></head><body>Fixture product</body></html>";

    [Theory]
    [InlineData("ordinary", true)] [InlineData("delivery", false)] [InlineData("store", false)]
    [InlineData("customer", false)] [InlineData("currency", false)] [InlineData("amount", false)]
    [InlineData("multi", false)] [InlineData("dates", false)] [InlineData("region", false)]
    [InlineData("different_url", false)] [InlineData("member_text", false)]
    public async Task Scope_requires_explicit_matching_unconditional_delivery_evidence(string kind, bool eligible)
    {
        var p = Product(); var o = p["offers"]!.AsObject();
        switch (kind)
        {
            case "delivery": o.Remove("availableDeliveryMethod"); break;
            case "store": o["availableAtOrFrom"] = "Adelaide"; break;
            case "customer": o["eligibleCustomerType"] = "Member"; break;
            case "currency": o["priceCurrency"] = "USD"; break;
            case "amount": o["price"] = 1; break;
            case "multi": o["eligibleQuantity"] = 2; break;
            case "dates": o["priceValidUntil"] = "2020-01-01"; break;
            case "region": o["eligibleRegion"] = "AU-SA"; break;
            case "different_url": o["url"] = "https://www.coles.com.au/product/other-54321"; break;
        }
        var html = Html(p) + (kind == "member_text" ? "<p>Members only price</p>" : "");
        var now = DateTimeOffset.UtcNow;
        var page = new RetailerPage(new(Url), html, now);
        var source = Assert.IsType<ProviderResult<ExtractedShopProduct>.Success>(await new ColesProductParser().ParseAsync(new(new(Url), Html(Product()), now), default)).Value;
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(source.Offer).Value;
        var result = await new RetailerPriceVerificationPolicy().ApplyAsync(page, source, offer, default);
        Assert.Equal(eligible, RetailerPriceVerificationPolicy.Eligible(result));
        Assert.Equal(eligible ? PriceScope.Online : PriceScope.Unknown, result.PriceScope);
        Assert.Equal(SourceType.RetailerPage, result.SourceType);
    }

    [PostgreSqlFact]
    public async Task Saves_private_evidence_replays_without_fetching_and_compares_partial_quantified_baskets()
    {
        await using var f = await Fixture.Create();
        var result = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.Equal("Saved", result.Status); Assert.True(result.IncludedInComparison);
        Assert.Equal(1, f.Handler.Calls);
        var replay = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.True(replay.Replayed); Assert.Equal(result.Id, replay.Id); Assert.Equal(1, f.Handler.Calls);
        var mismatch = await Assert.ThrowsAsync<UserImportException>(() => f.Service().CheckAsync(f.Owner.Id, f.Request with { Url = Url + "?other=1" }, default));
        Assert.Equal(409, mismatch.Status);
        Assert.Single(await f.Db.ShopProductPrices.ToArrayAsync()); Assert.Single(await f.Db.ShopProductPriceHistory.ToArrayAsync());
        var receipt = await f.Db.WebsitePriceVerifications.SingleAsync();
        Assert.Equal(64, receipt.ResponseHash.Length); Assert.Equal("Saved", receipt.Status);
        Assert.Equal("WebsitePriceCheck", (await f.Db.ContributionObservations.SingleAsync()).Source);
        var shopping = new InStoreShoppingService(f.Db, f.Clock, new());
        var comparison = (await shopping.ReadComparisonAsync(f.Owner.Id, f.List.Id, ["coles", "woolworths", "aldi"], default))!;
        var online = comparison.Groups.Single(g => g.PriceScope == "Online");
        Assert.Equal(12, online.Stores.Single(s => s.RetailerCode == "coles").KnownSubtotal); // Three packages.
        Assert.Equal(1, online.Stores.Single(s => s.RetailerCode == "coles").MissingItemCount);
        Assert.Null(online.Stores.Single(s => s.RetailerCode == "woolworths").KnownSubtotal);
        Assert.Equal(0, online.CommonItemCount); Assert.Null(online.CommonSplitSubtotal);
        Assert.All(online.Stores, s => Assert.Equal("partial_saved_coverage", s.Status));
        Assert.Equal(0, (await f.Db.UserAccounts.SingleAsync(a => a.Id == f.Owner.Id)).IsTrial ? 1 : 0);
        Assert.Equal(3, (await f.Db.ShoppingListProducts.SingleAsync(i => i.Id == f.Item.Id)).Quantity);
        Assert.Equal("Unpriced item", (await f.Db.Products.SingleAsync(p => p.Id != f.Item.ProductId)).Name);
        // A receipt with an unsupported policy must not certify comparison totals.
        receipt.PolicyVersion = "unsupported-policy"; await f.Db.SaveChangesAsync();
        var excluded = (await shopping.ReadComparisonAsync(f.Owner.Id, f.List.Id, ["coles"], default))!;
        Assert.Null(excluded.Groups.Single(g => g.PriceScope == "Online").Stores.Single().KnownSubtotal);
    }

    [Theory]
    [InlineData("observed", false)] [InlineData("explicit_delivery", true)]
    [InlineData("wrong_sku", false)] [InlineData("wrong_product_url", false)]
    [InlineData("conditional_unit", false)] [InlineData("member_unit", false)]
    [InlineData("unit_currency", false)] [InlineData("unit_amount", false)]
    [InlineData("unit_quantity", false)] [InlineData("location", false)]
    public async Task Woolworths_sku_and_equivalent_urls_bind_unit_metadata_but_do_not_invent_scope(string kind, bool eligible)
    {
        var now = DateTimeOffset.UtcNow;
        var url = new Uri("https://www.woolworths.com.au/shop/productdetails/793114");
        var observed = WoolworthsProductParserTests.WeetBixPage();
        var source = Assert.IsType<ProviderResult<ExtractedShopProduct>.Success>(await new WoolworthsProductParser().ParseAsync(new(url, observed, now), default)).Value;
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(source.Offer).Value;
        var html = WoolworthsProductParserTests.WeetBixPage((p, _) => {
            var o = p["offers"]!.AsObject(); var unit = o["priceSpecification"]!.AsObject();
            if (kind != "observed") o["availableDeliveryMethod"] = "http://purl.org/goodrelations/v1#DeliveryModeParcelService";
            switch (kind)
            {
                case "wrong_sku": p["sku"] = "999"; break;
                case "wrong_product_url": p["url"] = "https://www.woolworths.com.au/shop/productdetails/999"; break;
                case "conditional_unit": unit["@type"] = "CompoundPriceSpecification"; break;
                case "member_unit": unit["priceType"] = "MemberPrice"; break;
                case "unit_currency": unit["priceCurrency"] = "USD"; break;
                case "unit_amount": unit["price"] = -1; break;
                case "unit_quantity": unit["eligibleQuantity"] = 2; break;
                case "location": o["availableAtOrFrom"] = "Adelaide"; break;
            }
        });
        var result = await new RetailerPriceVerificationPolicy().ApplyAsync(new(url, html, now), source, offer, default);
        Assert.Equal(eligible, RetailerPriceVerificationPolicy.Eligible(result));
        Assert.Null(result.Location); Assert.Equal(5, result.Price);
    }

    [PostgreSqlFact]
    public async Task Identity_explanations_separate_conflicting_fields_from_missing_evidence_and_preserve_replay()
    {
        await using var f = await Fixture.Create();
        var product = await f.Db.Products.SingleAsync(p => p.Id == f.Item.ProductId);
        product.GTIN = null; product.Brand = "Another brand";
        await f.Db.SaveChangesAsync();
        var p = Product(); p["offers"]!.AsObject().Remove("availableDeliveryMethod");
        f.Handler.Body = Html(p);
        var conflict = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.Equal("IdentityConflict", conflict.Status); Assert.Contains("Different fields: brand", conflict.Message);
        Assert.Contains("Missing on one or both records: barcode", conflict.Message);
        Assert.Contains("scope is also unconfirmed", conflict.Message);
        Assert.False(conflict.IncludedInComparison);
        var replay = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.True(replay.Replayed); Assert.Equal(conflict.Message, replay.Message); Assert.Equal(1, f.Handler.Calls);

        product = await f.Db.Products.SingleAsync(x => x.Id == f.Item.ProductId);
        product.Brand = "Fixture"; await f.Db.SaveChangesAsync();
        var incomplete = await f.Service().CheckAsync(f.Owner.Id, f.Request with { RequestId = Guid.NewGuid() }, default);
        Assert.Equal("IdentityIncomplete", incomplete.Status); Assert.Contains("not enough evidence", incomplete.Message);
        Assert.False(incomplete.IncludedInComparison);
        Assert.Empty(await f.Db.ShopProductPrices.ToArrayAsync()); Assert.Empty(await f.Db.ContributionObservations.ToArrayAsync());
    }

    [Theory]
    [InlineData("unknown", "NotComparable")] [InlineData("missing", "MissingPrice")]
    [InlineData("different", "IdentityConflict")] [InlineData("blocked", "Unavailable")]
    [InlineData("stale_item", "Conflict")] [InlineData("inactive", "Conflict")]
    public async Task Failed_checks_preserve_missing_prices_and_do_not_create_history(string kind, string status)
    {
        await using var f = await Fixture.Create(); var p = Product();
        if (kind == "unknown") p["offers"]!.AsObject().Remove("availableDeliveryMethod");
        if (kind == "missing") p.Remove("offers");
        if (kind == "different") p["gtin"] = "9300675014779";
        f.Handler.Body = kind == "blocked" ? "<html><head><title>Access Denied</title></head></html>" : Html(p);
        if (kind == "stale_item") f.Handler.Before = async () => { await f.Db.ShoppingListProducts.Where(i => i.Id == f.Item.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.UpdatedDate, f.Item.UpdatedDate.AddSeconds(1))); };
        if (kind == "inactive") f.Handler.Before = async () => { await f.Db.UserAccounts.Where(a => a.Id == f.Owner.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false)); };
        var result = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.Equal(status, result.Status); Assert.False(result.IncludedInComparison);
        Assert.Empty(await f.Db.ShopProductPrices.ToArrayAsync()); Assert.Empty(await f.Db.ShopProductPriceHistory.ToArrayAsync());
        Assert.Empty(await f.Db.ShopProducts.ToArrayAsync());
    }

    [PostgreSqlFact]
    public async Task Common_basket_totals_do_not_rank_a_smaller_partial_basket_as_the_full_winner()
    {
        await using var f = await Fixture.Create();
        Assert.Equal("Saved", (await f.Service().CheckAsync(f.Owner.Id, f.Request, default)).Status);
        const string woolUrl = "https://www.woolworths.com.au/shop/productdetails/12345/fixture-milk";
        var wool = Product(); wool["url"] = woolUrl; wool["offers"]!["url"] = woolUrl; wool["offers"]!["price"] = 3;
        f.Handler.Body = Html(wool);
        Assert.Equal("Saved", (await f.Service().CheckAsync(f.Owner.Id, f.Request with { RequestId = Guid.NewGuid(), Url = woolUrl }, default)).Status);
        var missing = await f.Db.ShoppingListProducts.Include(i => i.Product).SingleAsync(i => i.Id != f.Item.Id);
        missing.Product.GTIN = "9300675014779"; missing.Product.Brand = "Fixture"; missing.Quantity = 2;
        await f.Db.SaveChangesAsync();
        const string riceUrl = "https://www.coles.com.au/product/fixture-rice-54321";
        var rice = Product(); rice["url"] = riceUrl; rice["sku"] = "54321"; rice["name"] = "Unpriced item";
        rice["gtin"] = "9300675014779"; rice["offers"]!["url"] = riceUrl; rice["offers"]!["price"] = 5;
        f.Handler.Body = Html(rice);
        Assert.Equal("Saved", (await f.Service().CheckAsync(f.Owner.Id, new(Guid.NewGuid(), f.List.Id, missing.Id, missing.UpdatedDate, riceUrl), default)).Status);
        var comparison = (await new InStoreShoppingService(f.Db, f.Clock, new()).ReadComparisonAsync(f.Owner.Id, f.List.Id, ["coles", "woolworths"], default))!;
        var online = comparison.Groups.Single(g => g.PriceScope == "Online");
        var c = online.Stores.Single(s => s.RetailerCode == "coles");
        var w = online.Stores.Single(s => s.RetailerCode == "woolworths");
        Assert.Equal("complete_saved_coverage", c.Status); Assert.Equal(22m, c.KnownSubtotal);
        Assert.Equal("partial_saved_coverage", w.Status); Assert.Equal(9m, w.KnownSubtotal);
        Assert.Equal(1, w.MissingItemCount); Assert.Equal(1, online.CommonItemCount);
        Assert.Equal(12m, c.CommonSubtotal); Assert.Equal(9m, w.CommonSubtotal); Assert.Equal(9m, online.CommonSplitSubtotal);
        Assert.Contains(comparison.Limitations, l => l.Contains("partial subtotals cannot establish"));
    }

    [PostgreSqlFact]
    public async Task Other_accounts_and_stale_revisions_never_trigger_retailer_requests()
    {
        await using var f = await Fixture.Create();
        var other = new UserAccount { DisplayName = "Other", CreatedDate = f.Item.UpdatedDate, UpdatedDate = f.Item.UpdatedDate };
        f.Db.Add(other); await f.Db.SaveChangesAsync();
        Assert.Equal(404, (await Assert.ThrowsAsync<UserImportException>(() => f.Service().CheckAsync(other.Id, f.Request, default))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<UserImportException>(() => f.Service().CheckAsync(f.Owner.Id, f.Request with { ExpectedUpdatedDate = f.Item.UpdatedDate.AddSeconds(-1) }, default))).Status);
        Assert.Equal(0, f.Handler.Calls);
        var saved = await f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        Assert.Equal(404, (await Assert.ThrowsAsync<UserImportException>(() => f.Service().ReadAsync(other.Id, saved.Id, default))).Status);
    }

    [PostgreSqlFact]
    public async Task Concurrent_retry_returns_pending_receipt_and_does_not_fetch_twice()
    {
        await using var f = await Fixture.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Handler.Before = async () => { started.SetResult(); await release.Task; };
        var first = f.Service().CheckAsync(f.Owner.Id, f.Request, default);
        await started.Task;
        await using var secondDb = f.NewDb();
        var pending = await f.Service(secondDb).CheckAsync(f.Owner.Id, f.Request, default);
        Assert.True(pending.Replayed); Assert.Equal("Checking", pending.Status);
        release.SetResult(); Assert.Equal("Saved", (await first).Status);
        Assert.Equal(1, f.Handler.Calls);
        Assert.Equal("Saved", (await f.Service(secondDb).ReadAsync(f.Owner.Id, pending.Id, default)).Status);
    }

    [PostgreSqlFact]
    public async Task Website_routes_require_a_session_and_browser_protection()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var original = new AccountSecurityTests.SecurityFactory();
        await using var app = original.WithWebHostBuilder(builder => builder.ConfigureServices(IsolateMail));
        using var client = app.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(CookieRequestProtection.HeaderName, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/website-price-verifications", new { })).StatusCode);
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Verification-Fixture9!", "Fixture"));
        Assert.True(registered.IsSuccessStatusCode, await registered.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove(CookieRequestProtection.HeaderName);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/website-price-verifications", new { })).StatusCode);
    }

    [WebsiteBrowserFact]
    public async Task Browser_import_selection_check_and_comparison_use_real_account_services_without_an_extension()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        var transport = new Handler();
        await using var original = new AccountSecurityTests.SecurityFactory();
        await using var app = original.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        { IsolateMail(services); services.AddSingleton<IHttpClientFactory>(transport); }));
        using var client = app.CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(CookieRequestProtection.HeaderName, "1");
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Browser-Verification9!", "Browser fixture"));
        Assert.True(register.IsSuccessStatusCode, await register.Content.ReadAsStringAsync());
        var session = (await register.Content.ReadFromJsonAsync<CurrentSessionResponse>())!;
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true });
        var page = await browser.NewPageAsync();
        // Only website API transport is forwarded to the real isolated application.
        // Retailer transport alone uses deterministic fixture evidence, never live prices.
        await page.RouteAsync("**/api/**", async route =>
        {
            var uri = new Uri(route.Request.Url);
            using var request = new HttpRequestMessage(new HttpMethod(route.Request.Method), uri.PathAndQuery);
            if (route.Request.PostData is { } body) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            if (route.Request.Headers.TryGetValue("x-myshoppinglist-account", out var fence)) request.Headers.Add("X-MyShoppingList-Account", fence);
            using var response = await client.SendAsync(request);
            await route.FulfillAsync(new() { Status = (int)response.StatusCode, Body = await response.Content.ReadAsStringAsync(),
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json" });
        });
        await page.GotoAsync("http://localhost:3001/research");
        await page.GetByText("Import a response from an AI app that cannot submit").ClickAsync();
        var submission = new ResearchSubmission(Guid.NewGuid(), "Browser verification fixture", ResearchWorkflow.Version,
            [new("milk", "coles", Url, new() { Name = "Fixture Milk 2L", Brand = "Fixture", GTIN = "4006381333931" },
                "Synthetic browser evidence, not a live retailer observation.", DateTimeOffset.UtcNow.AddMinutes(-1), 99)]);
        await page.GetByLabel("AI research response").FillAsync(JsonSerializer.Serialize(submission, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await page.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Import for review", Exact = true }).ClickAsync();
        await page.GetByRole(Microsoft.Playwright.AriaRole.Heading, new() { Name = "Fixture Milk 2L", Exact = true }).WaitForAsync();
        await page.GetByLabel("Package quantity", new() { Exact = true }).FillAsync("3");
        await page.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Choose and add to list", Exact = true }).ClickAsync();
        var panel = page.GetByRole(Microsoft.Playwright.AriaRole.Region, new() { Name = "Check candidate price", Exact = true });
        await panel.GetByRole(Microsoft.Playwright.AriaRole.Combobox, new() { Name = "List item", Exact = true }).WaitForAsync();
        await panel.GetByRole(Microsoft.Playwright.AriaRole.Button, new() { Name = "Check retailer price", Exact = true }).ClickAsync();
        await panel.GetByText("Saved price observation", new() { Exact = true }).WaitForAsync();
        Assert.Contains("$4.00", await panel.InnerTextAsync()); // Independent fixture response, not reported $99.
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var item = await db.ShoppingListProducts.SingleAsync(); Assert.Equal(3, item.Quantity);
        Assert.Equal(4, (await db.ShopProductPrices.SingleAsync()).Price);
        Assert.Equal(1, transport.Calls);
        var comparison = (await scope.ServiceProvider.GetRequiredService<InStoreShoppingService>()
            .ReadComparisonAsync(session.Account.Id, item.ShoppingListId, ["coles", "woolworths", "aldi"], default))!;
        Assert.Equal(12m, comparison.Groups.Single(g => g.PriceScope == "Online").Stores.Single(s => s.RetailerCode == "coles").KnownSubtotal);
        var context = new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        context.HttpContext.User = new(new System.Security.Claims.ClaimsIdentity([
            new(System.Security.Claims.ClaimTypes.NameIdentifier, session.Account.Id.ToString()), new("scope", "lists.read products.read")], "ValidatedTest"));
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var readTools = new myshoppinglist_api.Mcp.AccountReadTools(scope.ServiceProvider.GetRequiredService<ShoppingListService>(),
            scope.ServiceProvider.GetRequiredService<CurrentListService>(), scope.ServiceProvider.GetRequiredService<ProductLibraryService>(),
            new(db, clock), context, scope.ServiceProvider.GetRequiredService<InStoreShoppingService>(),
            Options.Create(new AiIntegrationOptions { FrontendOrigin = "http://localhost:3001" }));
        var read = await readTools.GetListItemsAsync(item.ShoppingListId.ToString(), pageSize: 1, includeComparison: true);
        Assert.Equal(4m, Assert.Single(Assert.Single(read.Items).SavedPrices).Price);
        Assert.Equal("RetailerPage", Assert.Single(read.Items[0].SavedPrices).Source);
        Assert.Equal(12m, read.Comparison!.Groups.Single(g => g.PriceScope == "Online").Stores.Single(s => s.RetailerCode == "coles").KnownSubtotal);
        Assert.Equal("http://localhost:3001/?listId=" + item.ShoppingListId, read.ListUrl);
        context.HttpContext = null;
        var listLink = panel.GetByRole(Microsoft.Playwright.AriaRole.Link, new() { Name = "Open this shopping list" });
        await listLink.ClickAsync();
        await page.GetByRole(Microsoft.Playwright.AriaRole.Region, new() { Name = "Editable shopping list", Exact = true })
            .GetByRole(Microsoft.Playwright.AriaRole.Heading, new() { Name = "Fixture Milk 2L", Exact = true }).WaitForAsync();
        Assert.Contains("listId=" + item.ShoppingListId, page.Url);
        Assert.Equal("selection_required", (await scope.ServiceProvider.GetRequiredService<CurrentListService>().ReadAsync(session.Account.Id, default)).Status);
        await browser.CloseAsync();
    }

    private sealed class WebsiteBrowserFactAttribute : FactAttribute
    {
        public WebsiteBrowserFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("MYSHOPPINGLIST_WEBSITE_BROWSER") != "1")
                Skip = "Requires the owned port 3001 frontend and an installed isolated Chrome test profile.";
        }
    }

    private static void IsolateMail(IServiceCollection services) => services.PostConfigure<EmailDeliveryOptions>(o =>
    {
        o.Enabled = true; o.Host = "127.0.0.1"; o.Port = 2525; o.ImplicitTls = false;
        o.Username = ""; o.Password = ""; o.FromAddress = "fixture@example.test";
        o.IncidentFromAddress = ""; o.CustomerReplyToAddress = ""; o.AllowLoopbackWithoutTls = true;
    });

    [PostgreSqlFact]
    public async Task Additive_migration_preserves_existing_data_and_refuses_populated_rollback()
    {
        var original = Environment.GetEnvironmentVariable("MYSHOPPINGLIST_TEST_CONNECTION")!;
        var schema = "codex_website_migration_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(original); await connection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection)) await create.ExecuteNonQueryAsync();
        try
        {
            await using var db = new MyShoppingListDbContext(new DbContextOptionsBuilder<MyShoppingListDbContext>().UseNpgsql(
                new NpgsqlConnectionStringBuilder(original) { SearchPath = schema, Pooling = false }.ConnectionString).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261122000100_AddAccountEmailChange");
            var owner = new UserAccount { DisplayName = "Preserved", Email = "preserved@example.test", PasswordHash = "fixture", PasswordSalt = "fixture", CreatedDate = DateTime.UtcNow, UpdatedDate = DateTime.UtcNow };
            owner.Id = (await db.Database.SqlQuery<long>($"""
                INSERT INTO "UserAccounts" ("DisplayName","Email","PasswordHash","PasswordSalt","IsTrial","IsActive","IsPaid","CreatedDate","UpdatedDate","ContributionBlocked")
                VALUES ({owner.DisplayName},{owner.Email},{owner.PasswordHash},{owner.PasswordSalt},false,true,false,{owner.CreatedDate},{owner.UpdatedDate},false) RETURNING "Id" AS "Value"
                """).ToArrayAsync()).Single();
            await migrator.MigrateAsync();
            Assert.Equal("Preserved", (await db.UserAccounts.SingleAsync()).DisplayName);
            var receiptId = Guid.NewGuid();
            db.WebsitePriceVerifications.Add(new() { Id = receiptId, UserAccountId = owner.Id, RequestId = Guid.NewGuid(),
                InputHash = "fixture", Url = Url, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow, ExpectedUpdatedDate = DateTime.UtcNow });
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<PostgresException>(() => db.WebsitePriceVerifications.Where(v => v.Id == receiptId).ExecuteUpdateAsync(s => s.SetProperty(v => v.EvidenceJson, "changed")));
            var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261122000100_AddAccountEmailChange"));
            Assert.Contains("Cannot remove populated website", failure.MessageText);
            Assert.Single(await db.WebsitePriceVerifications.ToArrayAsync());
        }
        finally { await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection); await drop.ExecuteNonQueryAsync(); }
    }

    private sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls; public string Body = Html(Product()); public Func<Task>? Before;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Interlocked.Increment(ref Calls); if (Before is not null) await Before(); return new(HttpStatusCode.OK) { Content = new StringContent(Body, System.Text.Encoding.UTF8, "text/html") }; }
    }
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly IsolatedDatabaseScope isolated;
        public readonly MyShoppingListDbContext Db;
        public readonly Handler Handler = new(); public readonly TimeProvider Clock = TimeProvider.System;
        public UserAccount Owner = null!; public ShoppingList List = null!; public ShoppingListProduct Item = null!;
        public WebsitePriceVerificationRequest Request => new(Guid.Empty, List.Id, Item.Id, Item.UpdatedDate, Url) { RequestId = RequestId };
        private readonly Guid RequestId = Guid.NewGuid();
        private Fixture(IsolatedDatabaseScope scope) { isolated = scope; Db = NewDb(); }
        public MyShoppingListDbContext NewDb() => new(new DbContextOptionsBuilder<MyShoppingListDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MYSHOPPINGLIST_TEST_CONNECTION")!).Options);
        public static async Task<Fixture> Create()
        {
            var f = new Fixture(await IsolatedDatabaseScope.CreateAsync());
            var now = new DateTime(DateTime.UtcNow.Ticks / 10 * 10, DateTimeKind.Utc);
            f.Owner = new() { DisplayName = "Website fixture", CreatedDate = now, UpdatedDate = now };
            f.Db.Add(f.Owner); await f.Db.SaveChangesAsync();
            f.List = new() { UserAccountId = f.Owner.Id, Name = "Website test", CreatedDate = now, UpdatedDate = now };
            var product = new Product { UserAccountId = f.Owner.Id, Name = "Fixture Milk 2L", GTIN = "4006381333931", Brand = "Fixture", CreatedDate = now, UpdatedDate = now };
            var missing = new Product { UserAccountId = f.Owner.Id, Name = "Unpriced item", CreatedDate = now, UpdatedDate = now };
            f.Item = new() { ShoppingList = f.List, Product = product, Quantity = 3, AddedDate = now, UpdatedDate = now };
            f.Db.AddRange(f.Item, new ShoppingListProduct { ShoppingList = f.List, Product = missing, AddedDate = now, UpdatedDate = now });
            await f.Db.SaveChangesAsync(); return f;
        }
        public WebsitePriceVerificationService Service(MyShoppingListDbContext? context = null)
        {
            var db = context ?? Db; var urls = new ProductUrlValidator(new RetailerCatalog());
            return new(db, Clock, urls, new(Handler, urls, Options.Create(new RetailerHttpOptions()), Clock, NullLogger<RetailerHttpClient>.Instance),
                new ColesProductParser(), new WoolworthsProductParser(), new AldiProductParser(), new(), new(new()), new(db),
                new(db, Options.Create(new PriceOptions()), Clock, urls));
        }
        public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await isolated.DisposeAsync(); Handler.Dispose(); }
    }
}
