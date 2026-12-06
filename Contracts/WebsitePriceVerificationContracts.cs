using myshoppinglist_api.Providers.Models;

namespace myshoppinglist_api.Contracts;

// A website check never adds an item or changes the requested package quantity.
public sealed record WebsitePriceVerificationRequest(Guid RequestId, long ListId, long ItemId,
    DateTime ExpectedUpdatedDate, string? Url = null, Guid? CandidateId = null);
public sealed record WebsitePriceVerificationResult(Guid Id, string Status, string Message, string Url,
    DateTime CreatedAt, DateTime? CheckedAt = null, ProductIdentity? Product = null, decimal? Price = null,
    string Currency = "AUD", string PriceScope = "Unknown", string? Conditions = null,
    bool IncludedInComparison = false, bool Replayed = false);
