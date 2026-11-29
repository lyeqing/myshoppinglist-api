using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using myshoppinglist_api.Configuration;

namespace myshoppinglist_api.Security;

// Nginx and the website overwrite these headers. Loopback alone is not authority
// to reconstruct a public HTTPS request; a private ingress credential is required.
public sealed class TrustedIngressMiddleware(RequestDelegate next, IOptions<ReverseProxyOptions> options)
{
    public const string SecretHeader = "X-MyShoppingList-Ingress";
    public async Task InvokeAsync(HttpContext context)
    {
        var settings = options.Value;
        if (!settings.Enabled) { await next(context); return; }
        var headers = context.Request.Headers;
        var remote = context.Connection.RemoteIpAddress;
        var secret = headers[SecretHeader];
        var host = headers["X-Forwarded-Host"];
        var address = headers["X-Forwarded-For"];
        if (remote is null || !IPAddress.IsLoopback(remote.MapToIPv6().IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)
            || secret.Count != 1 || secret.ToString().Length != settings.IngressSecret.Length
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret.ToString()), Encoding.UTF8.GetBytes(settings.IngressSecret))
            || headers["X-Forwarded-Proto"].Count != 1 || headers["X-Forwarded-Proto"] != "https"
            || host.Count != 1 || !settings.AllowedHosts.Contains(host.ToString(), StringComparer.OrdinalIgnoreCase)
            || address.Count != 1 || !IPAddress.TryParse(address.ToString(), out var client))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(host.ToString());
        context.Connection.RemoteIpAddress = client;
        // Never leave the credential available to downstream request logging.
        headers.Remove(SecretHeader);
        headers.Remove("X-Forwarded-For");
        headers.Remove("X-Forwarded-Proto");
        headers.Remove("X-Forwarded-Host");
        await next(context);
    }
}
