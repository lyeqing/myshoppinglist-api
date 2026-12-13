namespace myshoppinglist_api.Contracts;

public sealed record ShoppingListComparisonResult(int Version, string ListId, string Coverage,
    int RemainingItemCount, DateTime CalculatedAt, ShoppingListComparisonGroup[] Groups, string[] Limitations,
    ShoppingListComparisonBasket? Selected = null, int? GroupCount = null, McpProductGroup[]? ProductGroups = null);
public sealed record ShoppingListComparisonBasket(string Name, decimal Subtotal, int PricedCount, int NeedsChoiceCount,
    ShoppingListComparisonMissingGroup[] MissingItems);
public sealed record ShoppingListComparisonMissingGroup(string ItemId, string Name, string Reason);
public sealed record ShoppingListComparisonGroup(string PriceScope, string Currency,
    int CommonItemCount, decimal? CommonSplitSubtotal, ShoppingListComparisonStore[] Stores);
public sealed record ShoppingListComparisonStore(string StoreId, string RetailerCode, string Store,
    string Status, int PricedItemCount, int MissingItemCount, decimal? KnownSubtotal, decimal? CommonSubtotal);
