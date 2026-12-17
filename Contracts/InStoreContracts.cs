namespace myshoppinglist_api.Contracts;

public sealed record InStoreRetailer(long Id, string Name);
public sealed record InStoreList(long Id, string Name, int RemainingCount, InStoreRetailer[] Retailers, int PendingGroupChoiceCount = 0);
public sealed record InStorePrice(long ShopId, string ShopName, decimal? Price, string Status, DateTime? CheckedDate,
    ShoppingListMultibuy? Multibuy = null, ShoppingListQuantityPrice? QuantityPrice = null, string? RefreshStatus = null, decimal? PreviousPrice = null, PriceObservationContext? Observation = null, ShoppingListSubstitutionChoice? Substitution = null);
public sealed record InStoreItem(ShoppingListItemResponse Item, InStorePrice[] Prices, PackAlternative[]? PackAlternatives = null, BrandAlternative[]? BrandAlternatives = null, ShoppingListSubstitutionChoice[]? Substitutions = null, bool CanRepairPrice = false);
public sealed record InStoreBasket(long ShopId, string ShopName, decimal Subtotal, int PricedCount,
    decimal ComparableSubtotal, decimal SavingsBySplitting, int NeedsChoiceCount = 0, int SubstitutionCount = 0);
public sealed record InStoreDetail(long Id, string Name, InStoreRetailer[] Retailers, InStoreItem[] Items,
    int RemainingCount, InStoreBasket[] Baskets, decimal SplitSubtotal, int SplitPricedCount,
    int ComparableCount, decimal ComparableSplitSubtotal, ComparisonStoreContext? StoreContext = null, int PendingGroupChoiceCount = 0,
    ShoppingListPlanningItem[]? PendingOptions = null);
