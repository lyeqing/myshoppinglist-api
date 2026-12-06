namespace myshoppinglist_api.Contracts;

public sealed record ShoppingListComparisonResult(int Version, string ListId, string Coverage,
    int RemainingItemCount, DateTime CalculatedAt, ShoppingListComparisonGroup[] Groups, string[] Limitations);
public sealed record ShoppingListComparisonGroup(string PriceScope, string Currency,
    int CommonItemCount, decimal? CommonSplitSubtotal, ShoppingListComparisonStore[] Stores);
public sealed record ShoppingListComparisonStore(string StoreId, string RetailerCode, string Store,
    string Status, int PricedItemCount, int MissingItemCount, decimal? KnownSubtotal, decimal? CommonSubtotal);
