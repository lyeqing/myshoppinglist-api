namespace myshoppinglist_api.Configuration;

public sealed class ReverseProxyOptions
{
    public bool Enabled { get; set; }
    public string IngressSecret { get; set; } = "";
    public string[] AllowedHosts { get; set; } = [];

    public bool Valid() => !Enabled || IngressSecret.Length == 64
        && IngressSecret.All(Uri.IsHexDigit) && AllowedHosts.Length > 0
        && AllowedHosts.All(h => Uri.CheckHostName(h) == UriHostNameType.Dns);
}
