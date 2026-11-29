using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Security;

namespace myshoppinglist_api.Tests;

public sealed class ProductionIngressTests
{
    private static readonly ReverseProxyOptions Settings = new()
    { Enabled = true, IngressSecret = new string('a', 64), AllowedHosts = ["api.myshoppinglist.win"] };

    private static DefaultHttpContext Request()
    {
        var c = new DefaultHttpContext();
        c.Connection.RemoteIpAddress = IPAddress.Loopback;
        c.Request.Host = new("127.0.0.1:5001");
        c.Request.Headers[TrustedIngressMiddleware.SecretHeader] = Settings.IngressSecret;
        c.Request.Headers["X-Forwarded-Host"] = "api.myshoppinglist.win";
        c.Request.Headers["X-Forwarded-For"] = "203.0.113.42";
        c.Request.Headers["X-Forwarded-Proto"] = "https";
        return c;
    }

    [Fact]
    public async Task Trusted_ingress_reconstructs_https_host_client_and_removes_credential()
    {
        var c = Request(); var reached = false;
        await new TrustedIngressMiddleware(context => {
            reached = true;
            Assert.True(context.Request.IsHttps);
            Assert.Equal("api.myshoppinglist.win", context.Request.Host.Value);
            Assert.Equal("203.0.113.42", context.Connection.RemoteIpAddress!.ToString());
            Assert.False(context.Request.Headers.ContainsKey(TrustedIngressMiddleware.SecretHeader));
            return Task.CompletedTask;
        }, Options.Create(Settings)).InvokeAsync(c);
        Assert.True(reached);
    }

    [Theory]
    [InlineData("remote", "203.0.113.1")]
    [InlineData("X-MyShoppingList-Ingress", "wrong")]
    [InlineData("X-Forwarded-Proto", "http")]
    [InlineData("X-Forwarded-Host", "evil.example")]
    [InlineData("X-Forwarded-Host", "api.myshoppinglist.win:443")]
    [InlineData("X-Forwarded-For", "203.0.113.42, 127.0.0.1")]
    [InlineData("X-Forwarded-For", "invalid")]
    [InlineData("X-Forwarded-For", "")]
    public async Task Spoofed_or_malformed_ingress_is_rejected(string name, string value)
    {
        var c = Request();
        if (name == "remote") c.Connection.RemoteIpAddress = IPAddress.Parse(value);
        else c.Request.Headers[name] = value;
        await new TrustedIngressMiddleware(_ => throw new Exception("Must not reach application"), Options.Create(Settings)).InvokeAsync(c);
        Assert.Equal(403, c.Response.StatusCode);
    }

    [Fact]
    public void Enabled_proxy_requires_secret_and_exact_hosts()
    {
        Assert.True(Settings.Valid());
        Assert.False(new ReverseProxyOptions { Enabled = true }.Valid());
        Assert.False(new ReverseProxyOptions { Enabled = true, IngressSecret = new string('a', 64), AllowedHosts = ["*"] }.Valid());
    }

    [Fact]
    public async Task Production_pipeline_preserves_origin_checks_and_issues_secure_cookies_without_redirects()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Services.Configure<ReverseProxyOptions>(o => {
            o.Enabled = true; o.IngressSecret = Settings.IngressSecret; o.AllowedHosts = Settings.AllowedHosts;
        });
        await using var app = builder.Build();
        app.Use((c, next) => { c.Connection.RemoteIpAddress = IPAddress.Loopback; return next(c); });
        app.UseMiddleware<TrustedIngressMiddleware>();
        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseMiddleware<CookieRequestProtection>();
        app.MapPost("/api/fixture", (HttpContext c) => {
            SessionCookie.Write(c, new string('a', 64), DateTime.UtcNow.AddHours(1), c.Request.IsHttps);
            return c.Connection.RemoteIpAddress!.ToString();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        async Task<HttpResponseMessage> Send(string origin, string address) {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/fixture");
            request.Headers.Add(TrustedIngressMiddleware.SecretHeader, Settings.IngressSecret);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-Host", "api.myshoppinglist.win");
            request.Headers.Add("X-Forwarded-For", address);
            request.Headers.Add("X-MyShoppingList-Request", "1");
            request.Headers.Add("Origin", origin);
            return await client.SendAsync(request);
        }
        foreach (var address in new[] { "203.0.113.41", "203.0.113.42" }) {
            using var response = await Send("https://api.myshoppinglist.win", address);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(address, await response.Content.ReadAsStringAsync());
            var cookie = response.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        }
        using var rejected = await Send("https://evil.example", "203.0.113.42");
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(rejected.Headers.Contains("Set-Cookie"));
    }
}
