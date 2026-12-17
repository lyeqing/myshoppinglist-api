namespace myshoppinglist_api.Contracts;

public sealed record McpPriceOutcome(string Status, string? Retailer = null, decimal? Price = null,
    string? Currency = null, DateTimeOffset? ObservedAt = null, bool? Selected = null, bool Verified = false);

public sealed record McpMutationResult(int Version, string Status, string RequestId, bool Replayed,
    string? ListId = null, string? ItemId = null, DateTime? UpdatedAt = null, string? SelectionVersion = null,
    bool ListArchived = false, string? ResearchJobId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SavedPriceResult[]? Results = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ProductName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Quantity = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    McpPriceOutcome? PriceOutcome = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Refreshed => Results?.Count(r => r.ObservationUpdated);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Failed => Results?.Length - Refreshed;
}
