using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;
using MatchType = myshoppinglist_api.Models.MatchType;

namespace myshoppinglist_api.Services;

public sealed class InStoreShoppingService(MyShoppingListDbContext db, TimeProvider clock, CatalogueFreshnessService freshness)
{
    private IQueryable<ShoppingList> Accessible(long accountId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.ShoppingLists.AsNoTracking().Where(l => l.UserAccountId == accountId && !l.IsArchived
            && (l.ExpiresDate == null || l.ExpiresDate > now) && l.UserAccount.IsActive
            && (!l.UserAccount.IsTrial || l.UserAccount.ExpiresDate > now));
    }

    public async Task<InStoreList[]> ListsAsync(long accountId, CancellationToken token)
    {
        var lists = await Accessible(accountId).OrderByDescending(l => l.UpdatedDate).ToArrayAsync(token);
        var ids = lists.Select(l => l.Id).ToArray();
        var options = await db.ShoppingListProducts.AsNoTracking().Where(i => ids.Contains(i.ShoppingListId)
            && !i.Product.IsDeleted && (i.Product.UserAccountId == null || i.Product.UserAccountId == accountId))
            .Select(i => new { i.ShoppingListId, i.ProductId, i.IsPurchased, i.IsHidden, i.ResearchGroupId, i.IsGroupChoice }).ToArrayAsync(token);
        var items = options.Where(i => !i.IsHidden && (i.ResearchGroupId == null || i.IsGroupChoice)).ToArray();
        var pending = options.Where(i => i.ResearchGroupId != null)
            .GroupBy(i => new { i.ShoppingListId, i.ResearchGroupId })
            .Where(g => !g.Any(i => i.IsGroupChoice) && g.Any(i => !i.IsHidden && !i.IsPurchased))
            .ToLookup(g => g.Key.ShoppingListId);
        var productIds = items.Select(i => i.ProductId).Distinct().ToArray();
        var mappings = await Mappings(productIds, accountId).ToArrayAsync(token);
        var preferred = await db.UserAccounts.AnyAsync(a => a.Id == accountId && a.CompareOnlyPreferredShops, token);
        var preferredRetailers = preferred ? await PreferredRetailers(accountId, token) : null;
        var originals = await db.Products.AsNoTracking().Where(p => productIds.Contains(p.Id)
            && (p.UserAccountId == null || p.UserAccountId == accountId)).ToArrayAsync(token);
        var suggestions = preferred ? new Dictionary<long, BrandAlternative[]>()
            : await BrandAlternativeService.ReadForProductsAsync(db, clock, accountId, originals, token);
        return lists.Select(l => new InStoreList(l.Id, l.Name, items.Count(i => i.ShoppingListId == l.Id && !i.IsPurchased),
            preferredRetailers ?? Retailers(mappings.Where(m => items.Any(i => i.ShoppingListId == l.Id && i.ProductId == m.ProductId)))
                .Concat(items.Where(i => i.ShoppingListId == l.Id).SelectMany(i => suggestions.GetValueOrDefault(i.ProductId, []))
                    .Select(a => new InStoreRetailer(a.Offer.ShopId, a.Offer.ShopName))).Distinct().OrderBy(s => s.Name).ToArray(), pending[l.Id].Count())).ToArray();
    }

    private Task<InStoreRetailer[]> PreferredRetailers(long accountId, CancellationToken token) =>
        ShoppingPreferencesService.AllowedShops(db, accountId).Where(s => s.Code == "coles" || s.Code == "woolworths"
            || (s.Code == "aldi" && db.ShopProducts.Any(m => m.ShopId == s.Id && m.IsActive
                && m.MatchType == MatchType.Exact && m.UserAccountId == accountId
                && m.Product.UserAccountId == accountId && !m.Product.IsDeleted)))
            .OrderBy(s => s.Name).Select(s => new InStoreRetailer(s.Id, s.Name)).ToArrayAsync(token);

    private IQueryable<ShopProduct> Mappings(long[] ids, long accountId)
    {
        var allowed = ShoppingPreferencesService.AllowedShops(db, accountId).Select(s => s.Id);
        return db.ShopProducts.AsNoTracking().Include(m => m.Shop)
            .Where(m => ids.Contains(m.ProductId) && m.IsActive && m.Shop.IsActive && m.MatchType == MatchType.Exact
                && m.UserAccountId == m.Product.UserAccountId && (m.UserAccountId == null || m.UserAccountId == accountId)
                && allowed.Contains(m.ShopId) && (m.Shop.Code == "coles" || m.Shop.Code == "woolworths"
                    || (m.Shop.Code == "aldi" && m.UserAccountId == accountId)));
    }
    private static InStoreRetailer[] Retailers(IEnumerable<ShopProduct> mappings) => mappings
        .Select(m => new InStoreRetailer(m.ShopId, m.Shop.Name)).Distinct().OrderBy(s => s.Name).ToArray();

    private async Task<InStoreItem[]> MarkRepairable(long account, long list, InStoreItem[] rows, CancellationToken ct)
    {
        if (!rows.Any(r => !r.Item.IsPurchased && r.Prices.All(p => p.Price == null))) return rows;
        var ids = await ProductLibraryService.GenericLines(db, account, list).Select(i => i.Id).ToHashSetAsync(ct);
        return rows.Select(r => r with { CanRepairPrice = ids.Contains(r.Item.Id) && r.Prices.All(p => p.Price == null) }).ToArray();
    }

    public async Task<InStoreDetail?> DetailAsync(long accountId, long listId, CancellationToken token)
    {
        if (await db.ShoppingListProducts.AnyAsync(i => i.ShoppingListId == listId && i.ShoppingList.UserAccountId == accountId && i.ResearchGroupId != null, token))
        {
            var plan = await new ShoppingListService(db, clock).PlanAsync(accountId, listId, token);
            if (plan is null) return null;
            var pending = plan.Items.Where(r => r.ResearchGroup is not null).GroupBy(ShoppingListBasketService.Key)
                .Where(g => !g.Any(r => r.ResearchGroup!.IsChosen))
                .SelectMany(g => g.Where(r => !r.Item.IsHidden && !r.Item.IsPurchased)).ToArray();
            var chosen = plan.Items.Where(r => (r.ResearchGroup is null || r.ResearchGroup.IsChosen) && !r.Item.IsHidden).ToArray();
            var chosenRows = chosen.Select(r => new InStoreItem(r.Item, r.Prices.Where(p => r.ResearchGroup is null || p.ShopId == r.Item.PreferredShopId).Select(p => new InStorePrice(p.ShopId, p.ShopName,
                p.IncludedInTotal ? p.Price : null, p.Status, p.CheckedDate, p.Multibuy, p.QuantityPrice,
                Observation: p.Observation, Substitution: p.Substitution)).ToArray(), r.PackAlternatives, r.BrandAlternatives, r.Substitutions)).ToArray();
            var chosenRetailers = plan.Retailers.Select(b => new InStoreRetailer(b.ShopId!.Value, b.Name)).ToArray();
            chosenRows = await MarkRepairable(accountId, listId, chosenRows, token);
            var summary = Summarize(listId, plan.Name, chosenRetailers, chosenRows);
            return summary with { StoreContext = plan.StoreContext, PendingGroupChoiceCount = pending.DistinctBy(ShoppingListBasketService.Key).Count(), PendingOptions = pending };
        }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var list = await Accessible(accountId).SingleOrDefaultAsync(l => l.Id == listId, token);
        if (list is null) return null;
        var items = await db.ShoppingListProducts.AsNoTracking().Include(i => i.Product)
            .Where(i => i.ShoppingListId == listId && !i.IsHidden && !i.Product.IsDeleted
                && (i.Product.UserAccountId == null || i.Product.UserAccountId == accountId)).OrderBy(i => i.Product.Name).ToArrayAsync(token);
        var mappings = await Mappings(items.Select(i => i.ProductId).Distinct().ToArray(), accountId).ToArrayAsync(token);
        var mappingIds = mappings.Select(m => m.Id).ToArray();
        var prices = await db.ShopProductPrices.AsNoTracking().Where(p => mappingIds.Contains(p.ShopProductId)
            && p.ShopLocationId == null && p.UserAccountId == p.ShopProduct.UserAccountId).ToArrayAsync(token);
        var refreshStatuses = await PriceRefreshService.ReadStatusesAsync(db, mappings, clock.GetUtcNow().UtcDateTime, token);
        var alternatives = await new PackAlternativeService(db, clock).ReadAsync(accountId, items.Select(i => i.Product).ToArray(), token);
        var brandAlternatives = await BrandAlternativeService.ReadForProductsAsync(db, clock, accountId, items.Select(i => i.Product).ToArray(), token);
        var rows = items.Select(i => new InStoreItem(new(i.Id, i.ShoppingListId,
            new(i.Product.Id, i.Product.Name, i.Product.Brand, i.Product.Variant, i.Product.PackQuantity, i.Product.PackSize, i.Product.PackUnit, i.Product.ImageUrl),
            i.Quantity, i.Notes, i.IsPurchased, i.PurchasedDate, i.IsHidden, i.PreferredShopId, i.AddedDate, i.UpdatedDate),
            mappings.Where(m => m.ProductId == i.ProductId).GroupBy(m => m.ShopId).Select(group =>
            {
                var mapping = group.First();
                var keys = group.Select(m => m.Id).ToArray();
                var price = prices.Where(p => keys.Contains(p.ShopProductId)).OrderByDescending(p => p.CheckedDate).ThenByDescending(p => p.Id).FirstOrDefault();
                var status = PriceStatus(price, clock.GetUtcNow(), freshness);
                var offer = status == "Fresh" ? SinglePriceMultibuy(price) : null;
                return new InStorePrice(mapping.ShopId, mapping.Shop.Name, status == "Fresh" ? price!.Price : null, status, price?.CheckedDate,
                    offer, status == "Fresh" ? PromotionCalculationService.Calculate(price!.Price, i.Quantity, offer) : null,
                    i.Product.UserAccountId is null && !i.IsPurchased ? refreshStatuses.GetValueOrDefault(mapping.Id) : null,
                    status != "Fresh" && price is { Currency: "AUD", Price: >= 0 } ? price.Price : null,
                    PriceObservationContextService.From(price, mapping.Shop.Code));
            }).OrderBy(p => p.ShopName).ToArray(), alternatives.GetValueOrDefault(i.ProductId, []), brandAlternatives.GetValueOrDefault(i.ProductId, []))).ToArray();
        if (!await Accessible(accountId).AnyAsync(l => l.Id == listId, token)) return null;
        var context = await ShoppingPreferencesService.ContextAsync(db, accountId, token, clock);
        var retailers = context.PreferredOnly ? await PreferredRetailers(accountId, token) : Retailers(mappings);
        if (context.PreferredOnly)
            rows = rows.Select(row => row with
            {
                Prices = retailers.Select(shop => row.Prices.FirstOrDefault(p => p.ShopId == shop.Id)
                ?? new InStorePrice(shop.Id, shop.Name, null, "Match not checked", null)).ToArray()
            }).ToArray();
        var substitutions = await new ShoppingListSubstitutionService(db, clock).ReadAsync(accountId, listId, items, brandAlternatives, token);
        rows = rows.Select(row => ShoppingListSubstitutionService.Apply(row, substitutions.GetValueOrDefault(row.Item.Id, []))).ToArray();
        if (!context.PreferredOnly)
            retailers = retailers.Concat(rows.SelectMany(r => r.BrandAlternatives ?? []).Select(a => new InStoreRetailer(a.Offer.ShopId, a.Offer.ShopName)))
                .Concat(rows.SelectMany(r => r.Substitutions ?? []).Select(s => new InStoreRetailer(s.ShopId, s.ShopName)))
                .Distinct().OrderBy(s => s.Name).ToArray();
        rows = await MarkRepairable(accountId, listId, rows, token);
        var result = Summarize(list.Id, list.Name, retailers, rows) with { StoreContext = context };
        await transaction.CommitAsync(token);
        return result;
    }

    // Stricter evidence policy for AI reads; the website retains its existing policy.
    public async Task<ShoppingListComparisonResult?> ReadComparisonAsync(long accountId, long listId,
        string[]? retailerCodes, CancellationToken token)
    {
        string[] supported = ["coles", "woolworths", "aldi"];
        var requested = retailerCodes ?? supported;
        if (requested.Length is < 1 or > 3 || requested.Distinct(StringComparer.Ordinal).Count() != requested.Length
            || requested.Any(code => !supported.Contains(code, StringComparer.Ordinal)))
            throw new UserImportException(400, "Choose distinct supported retailer codes.");
        if (await db.ShoppingListProducts.AnyAsync(i => i.ShoppingListId == listId && i.ShoppingList.UserAccountId == accountId && i.ResearchGroupId != null, token))
        {
            var plan = await new ShoppingListService(db, clock).PlanAsync(accountId, listId, token);
            if (plan is null) return null;
            var enabled = await ShoppingPreferencesService.AllowedShops(db, accountId).Where(s => requested.Contains(s.Code))
                .OrderBy(s => s.Code).Select(s => new { s.Id, s.Name, s.Code }).ToArrayAsync(token);
            var active = plan.Items.GroupBy(ShoppingListBasketService.Key).Where(g =>
                !(g.FirstOrDefault(r => r.ResearchGroup?.IsChosen == true) ?? g.First()).Item.IsPurchased
                && !(g.FirstOrDefault(r => r.ResearchGroup?.IsChosen == true) ?? g.First()).Item.IsHidden).SelectMany(g => g).ToArray();
            var summary = ShoppingListBasketService.Summarize(listId, plan.Name, active, enabled.Select(s => (s.Id, s.Name)).ToArray());
            var productGroups = active.GroupBy(ShoppingListBasketService.Key).Select(g =>
            {
                var first = g.First();
                var choice = g.FirstOrDefault(r => r.ResearchGroup?.IsChosen == true) ?? (first.ResearchGroup is null ? first : null);
                return new McpProductGroup(g.Key, first.ResearchGroup?.Query ?? first.Item.Product.Name,
                    g.Select(r => r.Item.Id.ToString(CultureInfo.InvariantCulture)).ToArray(), choice?.Item.Id.ToString(CultureInfo.InvariantCulture),
                    choice?.Item.PreferredShopId?.ToString(CultureInfo.InvariantCulture), choice?.Item.Quantity);
            }).ToArray();
            var group = new ShoppingListComparisonGroup("SavedPrices", "AUD", 0, null, enabled.Select(shop =>
            {
                var basket = summary.Retailers.Single(b => b.ShopId == shop.Id);
                return new ShoppingListComparisonStore(shop.Id.ToString(CultureInfo.InvariantCulture), shop.Code, shop.Name,
                    basket.MissingItems.Length == 0 ? "complete_saved_coverage" : "partial_saved_coverage", basket.PricedCount,
                    basket.MissingItems.Length, basket.PricedCount > 0 || summary.GroupCount == 0 ? basket.Subtotal : null, null);
            }).ToArray());
            return new(1, listId.ToString(CultureInfo.InvariantCulture), "whole_active_list", summary.GroupCount ?? 0, clock.GetUtcNow().UtcDateTime,
                [group], ["Includes saved AI prices. Source dates and locations are retained; unknown locations are not national prices.",
                    "One purchase per group. Brands and pack sizes can differ; quantities count packages.",
                    "Incomplete subtotals cannot establish the cheapest complete basket."],
                new(summary.Selected!.Name, summary.Selected.Subtotal, summary.Selected.PricedCount, summary.Selected.NeedsChoiceCount,
                    summary.Selected.MissingItems.Select(m => new ShoppingListComparisonMissingGroup(m.ItemId.ToString(CultureInfo.InvariantCulture), m.Name, m.Reason)).ToArray()), summary.GroupCount, productGroups);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var list = await Accessible(accountId).Where(l => !l.UserAccount.IsTrial).SingleOrDefaultAsync(l => l.Id == listId, token);
        if (list is null) return null;
        var now = clock.GetUtcNow();
        var items = await db.ShoppingListProducts.AsNoTracking().Include(i => i.Product)
            .Where(i => i.ShoppingListId == listId && !i.IsHidden && !i.IsPurchased && !i.Product.IsDeleted
                && (i.Product.UserAccountId == null || i.Product.UserAccountId == accountId))
            .OrderBy(i => i.Id).ToArrayAsync(token);
        var shops = await db.Shops.AsNoTracking().Where(s => requested.Contains(s.Code)).OrderBy(s => s.Code).ToArrayAsync(token);
        var allowed = await ShoppingPreferencesService.AllowedShops(db, accountId).Select(s => s.Id).ToArrayAsync(token);
        var mappings = await Mappings(items.Select(i => i.ProductId).Distinct().ToArray(), accountId)
            .Where(m => m.UserAccountId == accountId && m.Product.UserAccountId == accountId && requested.Contains(m.Shop.Code))
            .ToArrayAsync(token);
        var mappingIds = mappings.Select(m => m.Id).ToArray();
        var observations = await db.ShopProductPrices.AsNoTracking().Where(p => mappingIds.Contains(p.ShopProductId)
            && p.UserAccountId == accountId && p.ShopLocationId == null).ToArrayAsync(token);
        var observationIds = observations.Where(p => p.ContributionObservationId != null).Select(p => p.ContributionObservationId!.Value).ToArray();
        var websiteObservations = await db.ContributionObservations.AsNoTracking().Where(o => observationIds.Contains(o.Id)
            && o.UserAccountId == accountId && o.Source == "WebsitePriceCheck").Select(o => o.Id).ToArrayAsync(token);
        var verifiedObservations = await db.WebsitePriceVerifications.AsNoTracking().Where(v => v.UserAccountId == accountId
            && v.Status == "Saved" && v.PolicyVersion == RetailerPriceVerificationPolicy.Version && v.ContributionObservationId != null
            && websiteObservations.Contains(v.ContributionObservationId.Value)).Select(v => v.ContributionObservationId!.Value).ToArrayAsync(token);
        var groups = new[] { PriceScope.National, PriceScope.Online }.Select(scope =>
        {
            var retailers = shops.Where(s => allowed.Contains(s.Id)).Select(s => new InStoreRetailer(s.Id, s.Name)).ToArray();
            var rows = items.Select(i => new InStoreItem(new(i.Id, listId,
                new(i.Product.Id, i.Product.Name, i.Product.Brand, i.Product.Variant, i.Product.PackQuantity, i.Product.PackSize, i.Product.PackUnit, i.Product.ImageUrl),
                i.Quantity, i.Notes, false, null, false, i.PreferredShopId, i.AddedDate, i.UpdatedDate),
                retailers.Select(shop =>
                {
                    var keys = mappings.Where(m => m.ProductId == i.ProductId && m.ShopId == shop.Id).Select(m => m.Id).ToArray();
                    var p = observations.Where(p => keys.Contains(p.ShopProductId) && p.PriceScope == scope)
                        .OrderByDescending(p => p.CheckedDate).ThenByDescending(p => p.Id).FirstOrDefault();
                    var eligible = p is not null && (p.SourceType is SourceType.BrowserExtension or SourceType.RetailerPage)
                        && (p.ContributionObservationId is not { } evidence || !websiteObservations.Contains(evidence) || verifiedObservations.Contains(evidence))
                        && p.CheckedDate <= now.UtcDateTime && !string.IsNullOrWhiteSpace(p.SourceUrl)
                        && PriceStatus(p, now, freshness) == "Fresh";
                    return new InStorePrice(shop.Id, shop.Name, eligible ? p!.Price : null,
                        eligible ? "saved_observation" : "missing_or_ineligible", p?.CheckedDate,
                        eligible ? SinglePriceMultibuy(p) : null);
                }).ToArray())).ToArray();
            var summary = Summarize(listId, list.Name, retailers, rows);
            return new ShoppingListComparisonGroup(scope.ToString(), "AUD", summary.ComparableCount,
                summary.ComparableCount > 0 ? summary.ComparableSplitSubtotal : null,
                requested.Select(code =>
                {
                    var shop = shops.SingleOrDefault(s => s.Code == code);
                    var basket = summary.Baskets.SingleOrDefault(b => b.ShopId == shop?.Id);
                    var status = shop is null || !shop.IsActive ? "unavailable" : !allowed.Contains(shop.Id) ? "disabled_by_preferences"
                        : basket!.PricedCount == items.Length ? "complete_saved_coverage" : "partial_saved_coverage";
                    return new ShoppingListComparisonStore(shop?.Id.ToString(CultureInfo.InvariantCulture) ?? "", code,
                        shop?.Name ?? code, status, basket?.PricedCount ?? 0, items.Length - (basket?.PricedCount ?? 0),
                        basket is not null && (basket.PricedCount > 0 || items.Length == 0) ? basket.Subtotal : null,
                        basket is not null && summary.ComparableCount > 0 ? basket.ComparableSubtotal : null);
                }).ToArray());
        }).ToArray();
        await transaction.CommitAsync(token);
        return new(1, listId.ToString(CultureInfo.InvariantCulture), "whole_active_list", items.Length, now.UtcDateTime, groups,
            ["Saved observations are not live prices or guaranteed savings.",
             "Totals exclude AI reports, shared evidence, stale or unknown-scope prices and branch-specific observations.",
             "National and online scopes are separate. Missing prices are unknown, never zero.",
             "Compare common-item totals only; partial subtotals cannot establish the cheapest complete basket.",
             "Only exact products are compared. No substitutions, retailer browsing or refresh work is performed."]);
    }

    public static string PriceStatus(ShopProductPrice? price, DateTimeOffset now, CatalogueFreshnessService freshness)
    {
        if (price is null) return "No price";
        if (!freshness.IsFresh(price.CheckedDate, now)) return "Stale price";
        if (price.InStock == false) return "Out of stock";
        if (price.Currency != "AUD" || price.Price < 0 || !PriceObservationContextService.SupportsGeneralComparison(price)) return "Not comparable";
        if (price.SpecialStartDate > now.UtcDateTime || price.SpecialEndDate < now.UtcDateTime) return "Offer not current";
        if (SinglePriceMultibuy(price) is not null) return "Fresh";
        if (Regex.IsMatch($"{price.SpecialType} {price.SpecialDescription}", @"multi.?buy|multi.?save|member|loyalty|\bbuy\s+\d|\d\s+for\b", RegexOptions.IgnoreCase)) return "Conditional offer";
        return "Fresh";
    }

    public static ShoppingListMultibuy? SinglePriceMultibuy(ShopProductPrice? price)
    {
        // Coles' parser keeps pricing.now as the single-pack price, separate from multibuy promotions.
        // Do not reinterpret unverified, member-only or other retailer offers as ordinary prices.
        if (price is not { SourceType: SourceType.RetailerPage, Currency: "AUD", Price: > 0 }
            || price.SpecialType is not ("MULTI_SAVE" or "SPECIAL")
            || !Uri.TryCreate(price.SourceUrl, UriKind.Absolute, out var url) || url.Scheme != "https"
            || url.Host is not ("www.coles.com.au" or "coles.com.au")) return null;
        var match = Regex.Match(price.SpecialDescription ?? "",
            @"\A\s*(?:(?:pick\s+any|any|buy)\s+)?(?<quantity>[2-9]|[1-9][0-9])\s+for\s+\$(?<total>[0-9]{1,6}(?:\.[0-9]{1,2})?)\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var quantity = int.Parse(match.Groups["quantity"].Value, CultureInfo.InvariantCulture);
        var total = decimal.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
        var savings = price.Price * quantity - total;
        if (total <= 0 || savings <= 0) return null;
        return new(quantity, total, total / quantity, savings);
    }

    public static InStoreDetail Summarize(long id, string name, InStoreRetailer[] retailers, InStoreItem[] items)
    {
        var remaining = items.Where(i => !i.Item.IsPurchased && !i.Item.IsHidden).ToArray();
        var priced = remaining.Where(i => i.Prices.Any(p => p.Price.HasValue)).ToArray();
        var comparable = remaining.Where(i => !i.Prices.Any(p => p.Substitution is not null) && retailers.Length >= 2 && retailers.All(s => i.Prices.Any(p => p.ShopId == s.Id && p.Price.HasValue))).ToArray();
        decimal LineTotal(InStoreItem i, InStorePrice p) => PromotionCalculationService.Calculate(p.Price!.Value, p.Substitution?.Quantity ?? i.Item.Quantity, p.Multibuy).Total;
        decimal Cheapest(InStoreItem i) => i.Prices.Where(p => p.Price.HasValue).Min(p => LineTotal(i, p));
        var split = comparable.Sum(Cheapest);
        var baskets = retailers.Select(s =>
        {
            var available = remaining.Where(i => i.Prices.Any(p => p.ShopId == s.Id && p.Price.HasValue)).ToArray();
            decimal Cost(InStoreItem i) => LineTotal(i, i.Prices.Single(p => p.ShopId == s.Id));
            var total = comparable.Sum(Cost);
            var needsChoice = remaining.Count(i => !i.Prices.Any(p => p.ShopId == s.Id && p.Price.HasValue)
                && (i.BrandAlternatives ?? []).Any(a => a.Offer.ShopId == s.Id && a.Offer.Status == "Fresh" && a.Offer.Price.HasValue));
            return new InStoreBasket(s.Id, s.Name, available.Sum(Cost), available.Length, total, total - split,
                needsChoice, available.Count(i => i.Prices.Any(p => p.ShopId == s.Id && p.Substitution is not null)));
        }).ToArray();
        return new(id, name, retailers, items, remaining.Length, baskets, priced.Sum(Cheapest), priced.Length, comparable.Length, split);
    }
}
