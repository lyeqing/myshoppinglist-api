namespace myshoppinglist_api.Models;

public sealed class WebsitePriceVerification
{
    public Guid Id { get; set; }
    public long UserAccountId { get; set; }
    public Guid RequestId { get; set; }
    public string InputHash { get; set; } = "";
    public long ListId { get; set; }
    public long ItemId { get; set; }
    public Guid? CandidateId { get; set; }
    public DateTime ExpectedUpdatedDate { get; set; }
    public string Url { get; set; } = "";
    public string Retailer { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string Status { get; set; } = "Checking";
    public string PolicyVersion { get; set; } = "website-1";
    public string ResponseHash { get; set; } = "";
    public string EvidenceJson { get; set; } = "{}";
    public string ResultJson { get; set; } = "{}";
    public long? MappingId { get; set; }
    public long? ContributionObservationId { get; set; }
}
