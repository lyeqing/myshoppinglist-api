namespace myshoppinglist_api.Services;

// Only server-authored guidance belongs here; never include submitted evidence.
public sealed class ResearchValidationException(string field, string reason, string[]? allowedValues = null)
    : Exception(reason)
{
    public string Field { get; } = field;
    public string[] AllowedValues { get; } = allowedValues ?? [];
}
