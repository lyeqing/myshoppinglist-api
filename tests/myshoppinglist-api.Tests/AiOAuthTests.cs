using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Authentication;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Mcp;
using myshoppinglist_api.Security;

namespace myshoppinglist_api.Tests;

[Collection("Import worker database")]
public sealed class AiOAuthTests
{
    [Fact]
    public void Client_limits_must_be_valid_subsets_and_unknown_clients_have_no_scopes()
    {
        var settings = new myshoppinglist_api.Configuration.AiIntegrationOptions {
            Issuer = "https://localhost/", Resource = "https://localhost/mcp", FrontendOrigin = "https://frontend.example",
            DevelopmentEphemeralKeys = true, Clients = [new() { ClientId = "limited", DisplayName = "Limited",
                RedirectUris = ["https://client.example/callback"] }] };
        Assert.Equal(settings.AllowedScopes, settings.ScopesFor("limited"));
        Assert.Empty(settings.ScopesFor("unknown"));
        foreach (var invalid in new string[][] { [], ["lists.read", "lists.read"], ["lists.write"] })
        {
            settings.Clients[0].AllowedScopes = invalid;
            Assert.Throws<InvalidOperationException>(() => AiIntegrationSetup.Validate(settings, true));
        }
    }

    [PostgreSqlTheory]
    [InlineData("test-ai", false)]
    [InlineData("test-writer", true)]
    public async Task Client_caps_limit_displayed_consent_grants_refresh_and_live_mcp_access(string clientId, bool writer)
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new OAuthFactory(true, true, clientLimits: true);
        using var browser = app.Client(true); using var remote = app.Client(false);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AiConnectionService>();
        var settings = scope.ServiceProvider.GetRequiredService<myshoppinglist_api.Configuration.AiIntegrationOptions>();
        await service.EnsureClientsAsync(default);
        (await browser.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Client-cap-password9!", "Client caps"))).EnsureSuccessStatusCode();
        var session = (await browser.GetFromJsonAsync<CurrentSessionResponse>("/api/auth/me"))!;
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var requested = "lists.read products.read lists.write research.read research.write offline_access";
        var authorizationUrl = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?> {
            ["client_id"] = clientId, ["redirect_uri"] = "https://client.example/callback", ["response_type"] = "code",
            ["scope"] = requested, ["resource"] = "https://localhost/mcp", ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) });
        var start = await remote.GetAsync(authorizationUrl);
        Assert.True(start.StatusCode == HttpStatusCode.Redirect, await start.Content.ReadAsStringAsync());
        var consent = await remote.GetAsync(start.Headers.Location);
        var requestUri = QueryHelpers.ParseQuery(consent.Headers.Location!.Query)["request_uri"].ToString();
        var preview = await browser.PostAsync("/api/ai/oauth/preview", Form(("client_id", clientId), ("request_uri", requestUri)));
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var description = await preview.Content.ReadFromJsonAsync<JsonElement>();
        var displayed = description.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!).ToArray();
        Assert.Equal(settings.ScopesFor(clientId).Order(), displayed.Order());
        Assert.Equal(writer, displayed.Contains("lists.write"));
        if (!writer)
        {
            var forged = await browser.PostAsync("/api/ai/oauth/authorize", Form(("client_id", clientId), ("request_uri", requestUri),
                ("decision", "approve"), ("expected_account_id", session.Account.Id.ToString()), ("approved_scopes", requested)));
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            await Assert.ThrowsAsync<myshoppinglist_api.Services.UserImportException>(() => service.ApproveAsync(session.Account.Id, clientId, ["lists.write"], default));
            // A rejected final consent consumes its cached protocol request.
            start = await remote.GetAsync(authorizationUrl);
            consent = await remote.GetAsync(start.Headers.Location);
            requestUri = QueryHelpers.ParseQuery(consent.Headers.Location!.Query)["request_uri"].ToString();
        }
        var approvedScopes = string.Join(' ', displayed.Append("offline_access"));
        var approved = await browser.PostAsync("/api/ai/oauth/authorize", Form(("client_id", clientId), ("request_uri", requestUri),
            ("decision", "approve"), ("expected_account_id", session.Account.Id.ToString()), ("approved_scopes", approvedScopes)));
        Assert.True(approved.StatusCode == HttpStatusCode.Redirect, await approved.Content.ReadAsStringAsync());
        var code = QueryHelpers.ParseQuery(approved.Headers.Location!.Query)["code"].ToString();
        var exchanged = await remote.PostAsync("/connect/token", Form(("client_id", clientId), ("grant_type", "authorization_code"),
            ("redirect_uri", "https://client.example/callback"), ("code", code), ("code_verifier", verifier), ("resource", "https://localhost/mcp")));
        Assert.True(exchanged.IsSuccessStatusCode, await exchanged.Content.ReadAsStringAsync());
        var token = await exchanged.Content.ReadFromJsonAsync<JsonElement>();
        var refresh = token.GetProperty("refresh_token").GetString()!;
        Assert.Equal(approvedScopes.Split(' ').Order(), token.GetProperty("scope").GetString()!.Split(' ').Order());
        remote.DefaultRequestHeaders.Authorization = new("Bearer", token.GetProperty("access_token").GetString());
        await using var transport = new HttpClientTransport(new() { Endpoint = new("https://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, remote);
        await using var sdk = await McpClient.CreateAsync(transport);
        Assert.NotEqual(true, (await sdk.CallToolAsync("get_current_list")).IsError);
        var input = new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["name"] = "Client cap fixture" };
        var created = await sdk.CallToolAsync("create_list", input);
        Assert.Equal(!writer, created.IsError == true);
        if (writer) Assert.True((await sdk.CallToolAsync("create_list", input)).StructuredContent!.Value.GetProperty("replayed").GetBoolean());
        // No existing access/refresh credential may outlive a narrower current client policy.
        settings.Clients.Single(c => c.ClientId == clientId).AllowedScopes = ["lists.read"];
        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.PostAsJsonAsync("/mcp", new { })).StatusCode);
        remote.DefaultRequestHeaders.Authorization = null;
        var deniedRefresh = await remote.PostAsync("/connect/token", Form(("client_id", clientId), ("grant_type", "refresh_token"), ("refresh_token", refresh)));
        Assert.Equal(HttpStatusCode.BadRequest, deniedRefresh.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Development_proxy_accepts_https_only_from_loopback_and_preserves_host_guard()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new OAuthFactory(loopbackProxy: true);
        using var start = app.Client(false);
        async Task<(int Status, string Scheme)> Probe(string peer, string host)
        {
            var response = await app.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Request.Method = "POST";
                context.Request.Scheme = "http";
                context.Request.Host = new("localhost");
                context.Request.Path = "/mcp";
                context.Request.Headers["X-Forwarded-Proto"] = "https";
                context.Request.Headers["X-Forwarded-Host"] = host;
            });
            return (response.Response.StatusCode, response.Request.Scheme);
        }
        Assert.Equal((401, "https"), await Probe("127.0.0.1", "localhost"));
        Assert.Equal((401, "https"), await Probe("::1", "localhost"));
        Assert.Equal((401, "http"), await Probe("203.0.113.10", "localhost"));
        // Disallowed forwarded hosts are ignored; a hostile direct Host is still rejected.
        var hostile = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = "POST";
            context.Request.Scheme = "http";
            context.Request.Host = new("attacker.example");
            context.Request.Path = "/mcp";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "attacker.example";
        });
        Assert.Equal(403, hostile.Response.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Consent_rechecks_the_source_session_after_credentials_are_revoked()
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync(); await using var app = new OAuthFactory();
        using var browser = app.Client(true);
        var response = await browser.PostAsJsonAsync("/api/auth/register", new RegisterRequest("revoked-consent@example.test", "Consent-password9!", "Consent tester"));
        response.EnsureSuccessStatusCode(); var account = (await response.Content.ReadFromJsonAsync<CurrentSessionResponse>())!;
        using var scope = app.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
        var session = await db.UserSessions.SingleAsync(s => s.UserAccountId == account.Account.Id);
        await db.UserSessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedDate, app.Clock.Now.UtcDateTime));
        var service = scope.ServiceProvider.GetRequiredService<AiConnectionService>();
        var error = await Assert.ThrowsAsync<myshoppinglist_api.Services.UserImportException>(() =>
            service.ApproveAsync(account.Account.Id, "test-ai", ["lists.read"], default, session.Id));
        Assert.Equal(403, error.Status); Assert.Empty(await db.AiConnections.ToArrayAsync());
    }

    [PostgreSqlFact]
    public async Task Code_pkce_consent_mcp_read_and_immediate_revocation_use_real_protocol_and_sdk()
    {
        var measurements = new ConcurrentQueue<KeyValuePair<string, object?>[]>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Meter.Name == "MyShoppingList.Mcp") meter.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => measurements.Enqueue(tags.ToArray()));
        listener.Start();
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new OAuthFactory();
        using var browser = app.Client(true);
        using var remote = app.Client(false);
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AiConnectionService>().EnsureClientsAsync(default);
        var register = await browser.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Long test passphrase 123!", "Account A"));
        register.EnsureSuccessStatusCode();
        var session = (await register.Content.ReadFromJsonAsync<CurrentSessionResponse>())!;
        using var otherBrowser = app.Client(true);
        (await otherBrowser.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Long test passphrase 123!", "Account B"))).EnsureSuccessStatusCode();
        var other = (await otherBrowser.GetFromJsonAsync<CurrentSessionResponse>("/api/auth/me"))!;
        var unauthenticated = await remote.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Contains("resource_metadata", unauthenticated.Headers.WwwAuthenticate.ToString());
        var metadata = await remote.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal("https://localhost/mcp", metadata.GetProperty("resource").GetString());
        var discovery = await remote.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        Assert.Equal("https://localhost/connect/token", discovery.GetProperty("token_endpoint").GetString());

        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var query = new Dictionary<string, string?> { ["client_id"] = "test-ai", ["redirect_uri"] = "https://client.example/callback",
            ["response_type"] = "code", ["scope"] = "lists.read offline_access", ["resource"] = "https://localhost/mcp",
            ["code_challenge_method"] = "S256", ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["state"] = "state-test" };
        foreach (var (key, value) in new[] { ("code_challenge", ""), ("code_challenge_method", "plain"), ("scope", "lists.write"), ("resource", "https://other.example/mcp"), ("redirect_uri", "https://attacker.example/callback") })
        {
            var invalid = new Dictionary<string, string?>(query) { [key] = value };
            var denied = await remote.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", invalid));
            Assert.DoesNotContain("code=", denied.Headers.Location?.ToString() ?? "");
            if (denied.Headers.Location is { } location) Assert.True(QueryHelpers.ParseQuery(location.Query).ContainsKey("error"));
            else Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            if (key == "redirect_uri") Assert.Null(denied.Headers.Location);
        }
        var cached = await remote.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", query));
        Assert.True(cached.StatusCode == HttpStatusCode.Redirect, await cached.Content.ReadAsStringAsync());
        // OpenIddict first redirects to the cached authorization request, then the application consent page.
        var consent = await remote.GetAsync(cached.Headers.Location);
        Assert.Equal(HttpStatusCode.Redirect, consent.StatusCode);
        Assert.StartsWith("https://frontend.example/ai/connect?", consent.Headers.Location!.ToString());
        var requestUri = QueryHelpers.ParseQuery(consent.Headers.Location.Query)["request_uri"].ToString();
        var preview = await browser.PostAsync("/api/ai/oauth/preview", Form(("request_uri", requestUri)));
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var description = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Test AI", description.GetProperty("clientName").GetString());
        var account = description.GetProperty("accountId").GetString()!;
        var changedAccount = await browser.PostAsync("/api/ai/oauth/authorize", Form(("request_uri", requestUri),
            ("decision", "approve"), ("expected_account_id", "0"), ("approved_scopes", "lists.read offline_access")));
        Assert.Equal(HttpStatusCode.Conflict, changedAccount.StatusCode);
        var approved = await browser.PostAsync("/api/ai/oauth/authorize", Form(("request_uri", requestUri),
            ("decision", "approve"), ("expected_account_id", account), ("approved_scopes", "lists.read offline_access")));
        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        var callback = QueryHelpers.ParseQuery(approved.Headers.Location!.Query);
        Assert.Equal("state-test", callback["state"]);
        var tokenResponse = await remote.PostAsync("/connect/token", Form(("grant_type", "authorization_code"),
            ("client_id", "test-ai"), ("redirect_uri", "https://client.example/callback"), ("code", callback["code"]!),
            ("code_verifier", verifier), ("resource", "https://localhost/mcp")));
        tokenResponse.EnsureSuccessStatusCode();
        var token = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(token.TryGetProperty("refresh_token", out var refresh));
        remote.DefaultRequestHeaders.Authorization = new("Bearer", token.GetProperty("access_token").GetString());
        await using var transport = new HttpClientTransport(new() { Endpoint = new("https://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp }, remote);
        await using var client = await McpClient.CreateAsync(transport);
        var discoveredTools = await client.ListToolsAsync();
        Assert.Contains(discoveredTools, t => t.Name == "get_my_lists");
        Assert.DoesNotContain(discoveredTools, t => t.Name == "refresh_saved_prices");
        // MCP accepts any output value, but outputSchema itself must be a JSON object.
        // A reflected return type of object otherwise emits boolean true and rejects the whole catalog in Claude.
        Assert.All(discoveredTools, tool =>
        {
            Assert.Equal("object", tool.ProtocolTool.InputSchema.GetProperty("type").GetString());
            if (tool.ProtocolTool.OutputSchema is { } schema) Assert.Equal(JsonValueKind.Object, schema.ValueKind);
        });
        var result = await client.CallToolAsync("get_my_lists");
        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal(new[] { "get_current_list", "get_list_items", "get_my_lists", "get_price_refresh_tasks", "get_research_instructions", "get_research_review", "get_shopping_context", "search_my_products" }, (await client.ListToolsAsync()).Select(t => t.Name).Order().ToArray());
        Assert.Equal(true, (await client.CallToolAsync("search_my_products")).IsError); // No products.read grant.
        Assert.Equal(true, (await client.CallToolAsync("get_list_items", new Dictionary<string, object?> { ["listId"] = other.ShoppingListId!.Value.ToString() })).IsError);
        var own = await client.CallToolAsync("get_list_items", new Dictionary<string, object?> { ["listId"] = session.ShoppingListId!.Value.ToString() });
        Assert.NotEqual(true, own.IsError);
        var comparison = await client.CallToolAsync("get_list_items", new Dictionary<string, object?>
        {
            ["listId"] = session.ShoppingListId!.Value.ToString(), ["includeComparison"] = true,
            ["retailerCodes"] = new[] { "coles", "woolworths", "aldi" }
        });
        Assert.NotEqual(true, comparison.IsError);
        var compared = JsonSerializer.SerializeToElement(comparison.StructuredContent);
        Assert.Equal("whole_active_list", compared.GetProperty("comparison").GetProperty("coverage").GetString());
        Assert.Equal("https://frontend.example/?listId=" + session.ShoppingListId, compared.GetProperty("listUrl").GetString());
        Assert.Equal(true, (await client.CallToolAsync("get_list_items", new Dictionary<string, object?>
            { ["listId"] = other.ShoppingListId!.Value.ToString(), ["includeComparison"] = true })).IsError);
        using (var forgedOrigin = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { }) })
        {
            forgedOrigin.Headers.Add("Origin", "https://attacker.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await remote.SendAsync(forgedOrigin)).StatusCode);
        }
        var connections = (await browser.GetFromJsonAsync<AiConnectionSummary[]>("/api/ai/connections"))!;
        Assert.Single(connections);
        Assert.NotNull(connections[0].LastUsedAt);
        Assert.Empty((await otherBrowser.GetFromJsonAsync<AiConnectionSummary[]>("/api/ai/connections"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await otherBrowser.DeleteAsync("/api/ai/connections/" + connections[0].Id)).StatusCode);
        app.Clock.Now += TimeSpan.FromMinutes(10);
        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.PostAsJsonAsync("/mcp", new { })).StatusCode);
        remote.DefaultRequestHeaders.Authorization = null;
        var renewed = await remote.PostAsync("/connect/token", Form(("grant_type", "refresh_token"), ("refresh_token", refresh.GetString()!), ("resource", "https://localhost/mcp")));
        renewed.EnsureSuccessStatusCode();
        var renewedToken = await renewed.Content.ReadFromJsonAsync<JsonElement>();
        refresh = renewedToken.GetProperty("refresh_token");
        remote.DefaultRequestHeaders.Authorization = new("Bearer", renewedToken.GetProperty("access_token").GetString());
        var revoked = await browser.DeleteAsync("/api/ai/connections/" + connections[0].Id);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.DeleteAsync("/api/ai/connections/" + connections[0].Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await remote.PostAsJsonAsync("/mcp", new { })).StatusCode);
        remote.DefaultRequestHeaders.Authorization = null;
        var refreshResponse = await remote.PostAsync("/connect/token", Form(("grant_type", "refresh_token"),
            ("client_id", "test-ai"), ("refresh_token", refresh.GetString()!)));
        Assert.Equal(HttpStatusCode.BadRequest, refreshResponse.StatusCode);
        Assert.Contains(measurements, tags => tags.Any(t => t.Key == "outcome" && Equals(t.Value, "success")));
        Assert.Contains(measurements, tags => tags.Any(t => t.Key == "outcome" && Equals(t.Value, "rejected")));
        Assert.All(measurements, tags => Assert.Equal(new[] { "outcome", "tool" }, tags.Select(t => t.Key).Order().ToArray()));
    }

    [PostgreSqlFact]
    public Task Official_sdk_discovers_metadata_and_completes_its_own_oauth_pkce_and_state_flow() => SdkFlowAsync(false, false);

    [PostgreSqlFact]
    public Task Official_sdk_write_grant_updates_the_same_lists_seen_by_the_website() => SdkFlowAsync(true, true);

    [PostgreSqlFact]
    public Task Enabling_write_tools_does_not_upgrade_a_read_only_grant() => SdkFlowAsync(true, false);

    [PostgreSqlTheory]
    [InlineData("test-ai", true)]
    [InlineData("test-claude", true)]
    [InlineData("test-ai", false)]
    [InlineData("test-claude", false)]
    public Task Official_sdk_submits_reviews_and_selects_research_without_verifying_a_price(string clientId, bool approveWrites) =>
        SdkFlowAsync(true, approveWrites, true, clientId);

    private static async Task SdkFlowAsync(bool enableWrites, bool approveWrites, bool research = false, string clientId = "test-ai")
    {
        await using var isolated = await IsolatedDatabaseScope.CreateAsync();
        await using var app = new OAuthFactory(enableWrites, research);
        var scopes = approveWrites ? research ? new[] { "lists.read", "lists.write", "research.read", "research.write" } : ["lists.read", "lists.write"] : ["lists.read"];
        using var browser = app.Client(true);
        using var remote = app.Client(false);
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AiConnectionService>().EnsureClientsAsync(default);
        (await browser.PostAsJsonAsync("/api/auth/register", new RegisterRequest(Guid.NewGuid() + "@example.test", "Long test passphrase 123!", "SDK owner"))).EnsureSuccessStatusCode();
        var callbacks = 0;
        await using var transport = new HttpClientTransport(new()
        {
            Endpoint = new("https://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp,
            OAuth = new ClientOAuthOptions
            {
                ClientId = clientId, RedirectUri = new("https://client.example/callback"), Scopes = scopes,
                AuthorizationCallbackHandler = async (flow, ct) =>
                {
                    callbacks++;
                    var cached = await browser.GetAsync(flow.AuthorizationUri, ct);
                    Assert.Equal(HttpStatusCode.Redirect, cached.StatusCode);
                    var consent = await browser.GetAsync(cached.Headers.Location, ct);
                    var requestUri = QueryHelpers.ParseQuery(consent.Headers.Location!.Query)["request_uri"].ToString();
                    var preview = await browser.PostAsync("/api/ai/oauth/preview", Form(("request_uri", requestUri), ("client_id", clientId)), ct);
                    preview.EnsureSuccessStatusCode();
                    var description = await preview.Content.ReadFromJsonAsync<JsonElement>(ct);
                    var approved = await browser.PostAsync("/api/ai/oauth/authorize", Form(("request_uri", requestUri),
                        ("decision", "approve"), ("expected_account_id", description.GetProperty("accountId").GetString()!),
                        ("approved_scopes", string.Join(' ', scopes)), ("client_id", clientId)), ct);
                    Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
                    var callback = QueryHelpers.ParseQuery(approved.Headers.Location!.Query);
                    return new AuthorizationResult { Code = callback["code"]!, State = callback["state"]!, Iss = callback["iss"] };
                }
            }
        }, remote);
        await using var client = await McpClient.CreateAsync(transport);
        Assert.NotEqual(true, (await client.CallToolAsync("get_my_lists")).IsError);
        Assert.Equal(1, callbacks);
        Assert.Contains("get_research_instructions", client.ServerInstructions);
        Assert.NotEqual(true, (await client.CallToolAsync("get_research_instructions")).IsError);
        Assert.Contains(await client.ListPromptsAsync(), p => p.Name == "research_groceries");
        if (research)
        {
            var refreshTool = Assert.Single(await client.ListToolsAsync(), t => t.Name == "refresh_saved_prices");
            Assert.True(refreshTool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("batch", out _));
            var request = ResearchTests.Submission();
            if (!approveWrites)
            {
                var deniedRefresh = await client.CallToolAsync("refresh_saved_prices", new Dictionary<string, object?> {
                    ["batch"] = new SavedPriceBatch(Guid.NewGuid(), 1, true, []) });
                Assert.Equal("insufficient_scope", deniedRefresh.StructuredContent!.Value.GetProperty("error").GetString());
                var denied = await client.CallToolAsync("submit_product_research", new Dictionary<string, object?> { ["submission"] = request });
                Assert.Equal("insufficient_scope", denied.StructuredContent!.Value.GetProperty("error").GetString());
                var deniedList = await client.CallToolAsync("create_list", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["name"] = "Denied" });
                Assert.Equal("insufficient_scope", deniedList.StructuredContent!.Value.GetProperty("error").GetString());
                return;
            }
            var invalid = await client.CallToolAsync("submit_product_research", new Dictionary<string, object?> {
                ["submission"] = request with { Issues = [new("woolworths", "invented-private-code", "PRIVATE EVIDENCE")] } });
            Assert.True(invalid.IsError);
            Assert.Equal("invalid_arguments", invalid.StructuredContent!.Value.GetProperty("error").GetString());
            Assert.Equal("issues[0].code", invalid.StructuredContent.Value.GetProperty("field").GetString());
            Assert.Contains("price_unavailable", invalid.StructuredContent.Value.GetProperty("allowedValues").EnumerateArray().Select(x => x.GetString()));
            Assert.DoesNotContain("PRIVATE EVIDENCE", invalid.StructuredContent.Value.ToString());
            var previous = app.Clock.Now.AddHours(-25);
            request = request with { RequestId = Guid.NewGuid(), Candidates = [request.Candidates[0] with { ObservedAt = previous }] };
            var submitted = await client.CallToolAsync("submit_product_research", new Dictionary<string, object?> { ["submission"] = request });
            Assert.NotEqual(true, submitted.IsError);
            var jobId = submitted.StructuredContent!.Value.GetProperty("researchJobId").GetString()!;
            var reviewed = await client.CallToolAsync("get_research_review", new Dictionary<string, object?> { ["jobId"] = jobId });
            Assert.NotEqual(true, reviewed.IsError);
            var candidate = reviewed.StructuredContent!.Value.GetProperty("candidates")[0].GetProperty("id").GetString()!;
            var ownList = (await browser.GetFromJsonAsync<ShoppingListManagement>("/api/shopping-lists/manage"))!.Lists.Single().Id;
            var selected = await client.CallToolAsync("add_product_to_list", new Dictionary<string, object?> {
                ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = ownList.ToString(), ["candidateId"] = candidate, ["quantity"] = 2 });
            Assert.NotEqual(true, selected.IsError);
            Assert.Equal(2, (await browser.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{ownList}/items"))!.Items.Single().Quantity);
            using var scope = app.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<MyShoppingListDbContext>();
            var mapping = await database.ShopProducts.SingleAsync();
            var refresh = await client.CallToolAsync("refresh_saved_prices", new Dictionary<string, object?> {
                ["batch"] = new SavedPriceBatch(Guid.NewGuid(), ownList, false, [
                    new(mapping.Id, mapping.ProductUrl, "Synthetic tissue price $11", previous,
                        "Kleenex tissue 12 rolls", 11, app.Clock.Now, PackQuantity: 12)]) });
            Assert.NotEqual(true, refresh.IsError);
            Assert.Equal("price_refreshed", refresh.StructuredContent!.Value.GetProperty("results")[0].GetProperty("status").GetString());
            var page = await browser.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{ownList}/items");
            Assert.Equal(2, page!.Items.Single().Quantity);
            Assert.Empty(await database.ShopProductPrices.ToArrayAsync());
            return;
        }
        if (!enableWrites) return;
        var requestId = Guid.NewGuid().ToString();
        var input = new Dictionary<string, object?> { ["requestId"] = requestId, ["name"] = "SDK-created list" };
        var created = await client.CallToolAsync("create_list", input);
        if (!approveWrites)
        {
            Assert.Equal(true, created.IsError);
            Assert.Equal("insufficient_scope", created.StructuredContent!.Value.GetProperty("error").GetString());
            Assert.Single((await browser.GetFromJsonAsync<ShoppingListManagement>("/api/shopping-lists/manage"))!.Lists);
            return;
        }
        Assert.NotEqual(true, created.IsError);
        var list = created.StructuredContent!.Value.GetProperty("listId").GetString()!;
        Assert.True((await client.CallToolAsync("create_list", input)).StructuredContent!.Value.GetProperty("replayed").GetBoolean());
        var selection = await client.CallToolAsync("set_current_list", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = list, ["expectedSelectionVersion"] = "0" });
        Assert.NotEqual(true, selection.IsError);
        Assert.Equal(long.Parse(list), (await browser.GetFromJsonAsync<CurrentSessionResponse>("/api/auth/me"))!.CurrentShoppingListId);
        var added = await client.CallToolAsync("add_product_to_list", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = list, ["genericName"] = "Unpriced pantry rice", ["quantity"] = 2 });
        Assert.NotEqual(true, added.IsError);
        var item = Assert.Single((await browser.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{list}/items"))!.Items);
        Assert.Equal(2, item.Quantity); Assert.Equal("Unpriced pantry rice", item.Product.Name);
        var updated = await client.CallToolAsync("update_list_item", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = list,
            ["itemId"] = item.Id.ToString(), ["expectedUpdatedAt"] = item.UpdatedDate.ToString("O"), ["quantity"] = 3 });
        Assert.NotEqual(true, updated.IsError);
        var timestamp = updated.StructuredContent!.Value.GetProperty("updatedAt").GetString()!;
        var stale = await client.CallToolAsync("update_list_item", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = list,
            ["itemId"] = item.Id.ToString(), ["expectedUpdatedAt"] = item.UpdatedDate.ToString("O"), ["quantity"] = 7 });
        Assert.Equal(true, stale.IsError);
        Assert.True(stale.StructuredContent!.Value.GetProperty("refreshRequired").GetBoolean());
        var removed = await client.CallToolAsync("remove_list_item", new Dictionary<string, object?> { ["requestId"] = Guid.NewGuid().ToString(), ["listId"] = list,
            ["itemId"] = item.Id.ToString(), ["expectedUpdatedAt"] = timestamp, ["confirm"] = true });
        Assert.NotEqual(true, removed.IsError);
        Assert.Empty((await browser.GetFromJsonAsync<ShoppingListItemPage>($"/api/shopping-lists/{list}/items"))!.Items);
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) => new(fields
        .Append((Key: "client_id", Value: "test-ai")).DistinctBy(f => f.Key).Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private sealed class OAuthFactory : WebApplicationFactory<Program>
    {
        private readonly bool enableWrites, research, loopbackProxy, clientLimits;
        private readonly string contentRoot;
        public OAuthFactory(bool enableWrites = false, bool research = false, bool loopbackProxy = false, bool clientLimits = false)
        {
            (this.enableWrites, this.research, this.loopbackProxy, this.clientLimits) = (enableWrites, research, loopbackProxy, clientLimits);
            contentRoot = Directory.CreateTempSubdirectory("codex-oauth-").FullName;
            foreach (var file in new[] { "appsettings.json", "appsettings.Development.json" })
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, file)))
                    File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(contentRoot, file));
        }
        public OAuthClock Clock { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Program reads developer settings before service registration. Use a
            // fixture root without appsettings.Local.json from the beginning.
            builder.UseContentRoot(contentRoot);
            builder.UseEnvironment("Development");
            builder.UseSetting("AiIntegration:DevelopmentLoopbackProxy", loopbackProxy ? "true" : "false");
            foreach (var (key, value) in new Dictionary<string, string> { ["Enabled"] = "true", ["Issuer"] = "https://localhost/",
                ["Resource"] = "https://localhost/mcp", ["FrontendOrigin"] = "https://frontend.example", ["DevelopmentEphemeralKeys"] = "true",
                ["Clients:0:ClientId"] = "test-ai", ["Clients:0:DisplayName"] = "Test AI", ["Clients:0:RedirectUris:0"] = "https://client.example/callback" })
                builder.UseSetting("AiIntegration:" + key, value);
            if (enableWrites)
            {
                builder.UseSetting("AiIntegration:AllowedScopes:0", "lists.read");
                builder.UseSetting("AiIntegration:AllowedScopes:1", "products.read");
                builder.UseSetting("AiIntegration:AllowedScopes:2", "lists.write");
                if (research)
                {
                    builder.UseSetting("AiIntegration:AllowedScopes:3", "research.read");
                    builder.UseSetting("AiIntegration:AllowedScopes:4", "research.write");
                }
            }
            if (research && !clientLimits)
            {
                builder.UseSetting("AiIntegration:Clients:1:ClientId", "test-claude");
                builder.UseSetting("AiIntegration:Clients:1:DisplayName", "Claude fixture");
                builder.UseSetting("AiIntegration:Clients:1:RedirectUris:0", "https://client.example/callback");
                foreach (var (value, index) in new[] { "lists.read", "products.read", "lists.write", "research.read", "research.write" }.Select((s, i) => (s, i)))
                    builder.UseSetting($"AiIntegration:Clients:1:AllowedScopes:{index}", value);
            }
            if (clientLimits)
            {
                builder.UseSetting("AiIntegration:Clients:0:AllowedScopes:0", "lists.read");
                builder.UseSetting("AiIntegration:Clients:0:AllowedScopes:1", "products.read");
                builder.UseSetting("AiIntegration:Clients:1:ClientId", "test-writer");
                builder.UseSetting("AiIntegration:Clients:1:DisplayName", "Test writer");
                builder.UseSetting("AiIntegration:Clients:1:RedirectUris:0", "https://client.example/callback");
                foreach (var (value, index) in new[] { "lists.read", "products.read", "lists.write", "research.read", "research.write" }.Select((s, i) => (s, i)))
                    builder.UseSetting($"AiIntegration:Clients:1:AllowedScopes:{index}", value);
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(Clock);
                services.RemoveAll<DbContextOptions<MyShoppingListDbContext>>();
                services.AddDbContext<MyShoppingListDbContext>(o => o.UseNpgsql(Environment.GetEnvironmentVariable("MYSHOPPINGLIST_TEST_CONNECTION")!));
            });
        }
        public HttpClient Client(bool cookies)
        {
            var client = CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = cookies, AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add(CookieRequestProtection.HeaderName, "1");
            return client;
        }
        public override async ValueTask DisposeAsync()
        {
            try { await base.DisposeAsync(); await Serilog.Log.CloseAndFlushAsync(); }
            finally
            {
                var root = Path.GetFullPath(contentRoot);
                if (!root.StartsWith(Path.Combine(Path.GetFullPath(Path.GetTempPath()), "codex-oauth-"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected OAuth fixture directory.");
                Directory.Delete(root, true);
            }
        }
    }
    private sealed class OAuthClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
