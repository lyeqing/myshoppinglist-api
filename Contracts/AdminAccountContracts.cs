namespace myshoppinglist_api.Contracts;

public sealed record AdminAccountUpdate(bool IsPaid, bool ContributionBlocked, bool IsActive, string Reason, DateTime ExpectedUpdatedDate);

public sealed record AdminAccountQuery(string? Search = null, string? State = null, string Sort = "created", string Direction = "desc", int Page = 1, int PageSize = 25);
public sealed record AdminAccountPage(AdminAccountSummary[] Items, int Total, int Page, int PageSize, int TotalPages);
public sealed record AdminAccountSummary
{
    public long Id { get; init; }
    public string? Email { get; init; }
    public string DisplayName { get; init; } = "";
    public bool IsPaid { get; init; }
    public bool IsTrial { get; init; }
    public bool IsActive { get; init; }
    public bool ContributionBlocked { get; init; }
    public bool ContributionEnabled { get; init; }
    public string? RestrictionReason { get; init; }
    public DateTime CreatedDate { get; init; }
    public DateTime UpdatedDate { get; init; }
    public DateTime? ExpiresDate { get; init; }
    public DateTime? LastSessionContact { get; init; }
    public DateTime? LastItemSave { get; init; }
    public int ListCount { get; init; }
    public int SavedItemCount { get; init; }
}
public sealed record AdminUsageWindow(int Days, DateTime From, int SavedItemRecords, int ImportsQueued, int ImportsProcessing,
    int ImportsCompleted, int ImportsPartial, int ImportsFailed, int ImportsCancelled);
public sealed record AdminAccountUsage(long AccountId, DateTime CheckedAt, int CurrentLists, int ArchivedLists, int SavedItemRecords,
    DateTime? LastSessionContact, int ActiveSessions, int LinkedExtensionDevices, AdminUsageWindow[] Windows);
