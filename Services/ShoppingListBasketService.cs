using myshoppinglist_api.Contracts;
using myshoppinglist_api.Models;

namespace myshoppinglist_api.Services;

// One calculation for website planning and AI comparisons. Research remains account-owned evidence.
public static class ShoppingListBasketService
{
    public static ShoppingListPlanningItem[] IncludeResearchPrices(ShoppingListPlanningItem[] rows,
        (long Id, string Name, string Code)[] shops) => rows.Select(row =>
    {
        var prices = row.Prices.ToList();
        foreach (var report in row.ResearchReports ?? [])
        {
            var shop = shops.FirstOrDefault(s => s.Code == report.Retailer);
            if (shop.Id == 0 || report.Currency != "AUD" || report.ReportedPrice is not >= 0) continue;
            // A usable independently observed price wins. Never persist a report as an observation.
            if (prices.Any(p => p.ShopId == shop.Id && p.IncludedInTotal && p.Price.HasValue)) continue;
            prices.RemoveAll(p => p.ShopId == shop.Id);
            prices.Add(new(shop.Id, shop.Name, report.ReportedPrice, true, "AI price", report.SourceUrl,
                report.ReportedAt.UtcDateTime, null,
                Observation: new(SourceType.AiResearch, Enum.TryParse<PriceScope>(report.PriceScope, out var scope) ? scope : PriceScope.Unknown, report.SourceUrl),
                RetailerProductName: report.ProductName));
        }
        return row with { Prices = prices.OrderBy(p => p.ShopName).ToArray() };
    }).ToArray();

    public static string Key(ShoppingListPlanningItem row) => row.ResearchGroup is { } group ? "group:" + group.Id : "item:" + row.Item.Id;

    public static ShoppingListPlan Summarize(long id, string name, ShoppingListPlanningItem[] rows,
        (long Id, string Name)[] shops)
    {
        var groups = rows.GroupBy(Key).ToArray();
        ShoppingListBasket Basket(long? shopId, string title, bool selected)
        {
            decimal subtotal = 0;
            var priced = 0; var choices = 0; var substitutions = 0;
            var missing = new List<ShoppingListMissingItem>();
            foreach (var group in groups)
            {
                var options = group.ToArray();
                var choice = options.SingleOrDefault(r => r.ResearchGroup?.IsChosen == true)
                    ?? (options.Length == 1 && options[0].ResearchGroup is null ? options[0] : null);
                var quantity = choice?.Item.Quantity ?? (options.Select(r => r.Item.Quantity).Distinct().Count() == 1 ? options[0].Item.Quantity : (int?)null);
                var candidates = options.SelectMany(row => row.Prices.Where(p => p.IncludedInTotal && p.Price.HasValue
                        && (shopId is null || p.ShopId == shopId)).Select(price => (Row: row, Price: price))).ToArray();
                if (selected)
                    candidates = choice is null ? [] : candidates.Where(p => p.Row.Item.Id == choice.Item.Id
                        && (choice.Item.PreferredShopId is null || p.Price.ShopId == choice.Item.PreferredShopId)).ToArray();
                // Multiple distinct products at one store require a deliberate choice at that store.
                else if (shopId.HasValue && candidates.Select(c => c.Row.Item.Id).Distinct().Count() > 1)
                    candidates = choice is null ? [] : candidates.Where(c => c.Row.Item.Id == choice.Item.Id).ToArray();
                decimal Total((ShoppingListPlanningItem Row, ShoppingListPrice Price) value) =>
                    PromotionCalculationService.Calculate(value.Price.Price!.Value,
                        value.Price.Substitution?.Quantity ?? quantity!.Value, value.Price.Multibuy).Total;
                var usable = quantity.HasValue && candidates.Length > 0;
                var needsChoice = selected && choice is null || quantity is null
                    || !selected && shopId.HasValue && options.Count(r => r.Prices.Any(p => p.ShopId == shopId && p.IncludedInTotal && p.Price.HasValue)) > 1 && candidates.Length == 0;
                if (usable)
                {
                    var best = candidates.OrderBy(Total).First();
                    subtotal += Total(best); priced++;
                    if (best.Price.Substitution is not null) substitutions++;
                }
                else
                {
                    if (needsChoice) choices++;
                    var row = choice ?? options[0];
                    missing.Add(new(row.Item.Id, row.ResearchGroup?.Query ?? row.Item.Product.Name,
                        needsChoice ? "Choose a product and store option" : "Price unknown for this store"));
                }
            }
            return new(shopId, title, subtotal, priced, missing.ToArray(), choices, substitutions);
        }
        return new(id, name, rows, Basket(null, "Lowest available basket", false),
            shops.Select(s => Basket(s.Id, s.Name, false)).ToArray(),
            Selected: Basket(null, "Your shopping total", true), GroupCount: groups.Length);
    }
}
