using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using myshoppinglist_api.Data;
using myshoppinglist_api.Providers;
using myshoppinglist_api.Security;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Providers.Coles;
using myshoppinglist_api.Providers.Woolworths;
using myshoppinglist_api.Providers.Http;
using myshoppinglist_api.Services;
using myshoppinglist_api.Workers;
using System.Net;
using Serilog;
using Serilog.Events;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using System.Threading.RateLimiting;
using myshoppinglist_api.Endpoints;
using myshoppinglist_api.Mcp;

// Exit before constructing the application host, logger or collection services.
if (args.Contains("--apply-personal-product-migration", StringComparer.Ordinal))
{
    Environment.ExitCode = await Program.RunLegacyProductMigrationApplyAsync(args);
    return;
}
if (args.Contains("--audit-personal-products", StringComparer.Ordinal))
{
    Environment.ExitCode = await Program.RunLegacyProductAuditAsync(args);
    return;
}
if (args.Contains("--plan-personal-product-migration", StringComparer.Ordinal))
{
    Environment.ExitCode = await Program.RunLegacyProductMigrationPreviewAsync(args);
    return;
}

Log.Logger = new LoggerConfiguration().MinimumLevel.Error()
    .WriteTo.Console(outputTemplate: Program.BootstrapConsoleOutputTemplate)
    .WriteTo.File("logs/myshoppinglist-.log", rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: 10485760, rollOnFileSizeLimit: true, retainedFileCountLimit: 14, shared: true,
        outputTemplate: Program.BootstrapFileOutputTemplate)
    .CreateBootstrapLogger();
try
{
    var builder = WebApplication.CreateBuilder(args);
    // Local credentials are excluded from source control. Environment variables take precedence.
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Configuration(builder.Configuration).ReadFrom.Services(services)
        .MinimumLevel.Override("myshoppinglist_api.Workers.PriceRefreshWorker", LogEventLevel.Information)
        .MinimumLevel.Override("myshoppinglist_api.Services.ColesExtensionTaskService", LogEventLevel.Information)
        .MinimumLevel.Override(PersonalRetailerComparisonService.LogSource, LogEventLevel.Information)
        .MinimumLevel.Override("myshoppinglist_api.Services.SocialAuthenticationService", LogEventLevel.Information)
        .MinimumLevel.Override(McpToolAudit.Source, LogEventLevel.Information)
        .MinimumLevel.Override("myshoppinglist_api.Services.OperationalEvents", LogEventLevel.Warning)
        .MinimumLevel.Override("myshoppinglist_api.Services.OperationsMaintenance", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Filter.ByIncludingOnly(Program.IncludeLogEvent));
    builder.Services.AddDbContext<MyShoppingListDbContext>(options =>
        options.UseNpgsql(builder.Configuration.GetConnectionString("MyShoppingList")));
    builder.Services.AddSingleton(new RetailerCatalog());
    builder.Services.AddSingleton<ProductUrlValidator>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<CatalogueFreshnessService>();
    builder.Services.AddScoped<SourceProductCacheService>();
    builder.Services.AddScoped<ColesExtensionTaskService>();
    builder.Services.AddScoped<IColesExtensionQueue>(s => s.GetRequiredService<ColesExtensionTaskService>());
    builder.Services.AddScoped<IWoolworthsExtensionQueue>(s => s.GetRequiredService<ColesExtensionTaskService>());
    builder.Services.AddOptions<ColesExtensionOptions>().BindConfiguration(ColesExtensionOptions.SectionName);
    builder.Services.AddOptions<RetailerWorkloadOptions>().BindConfiguration(RetailerWorkloadOptions.SectionName)
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddOptions<RetailerSearchOptions>().BindConfiguration(RetailerSearchOptions.SectionName)
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddSingleton<IRetailerSearchBrowser, RetailerSearchBrowser>();
    builder.Services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddScoped<TrialSessionService>();
    builder.Services.AddScoped<AccountAuthService>();
    builder.Services.AddAccountSecurity(builder.Configuration, builder.Environment);
    builder.Services.AddHttpContextAccessor();
    builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection("Admin"));
    builder.Services.AddScoped<AdminAccountService>();
    builder.Services.AddScoped<BrandAlternativeService>();
    builder.Services.AddScoped<ShopLocationService>();
    builder.Services.AddScoped<AdminHealthService>();
    builder.Services.AddOperations(builder.Configuration);
    builder.Services.AddTestBilling(builder.Configuration, builder.Environment);
    builder.Services.AddScoped<ContributionService>();
    builder.Services.AddAuthorization(o => o.AddPolicy("Administrator", p => p.RequireAuthenticatedUser().RequireClaim("administrator", "true")));
    builder.Services.AddAuthentication(SessionTokenAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, SessionTokenAuthenticationHandler>(SessionTokenAuthenticationHandler.SchemeName, _ => { })
        .AddScheme<AuthenticationSchemeOptions, ColesWorkerAuthenticationHandler>(ColesWorkerAuthenticationHandler.SchemeName, _ => { });
    builder.Services.AddSocialAuthentication(builder.Configuration, builder.Environment);
    builder.Services.AddAuthorization();
    builder.Services.AddAuthorization(o => o.AddPolicy("ColesWorkerOnly", p => p
        .AddAuthenticationSchemes(ColesWorkerAuthenticationHandler.SchemeName).RequireAuthenticatedUser().RequireClaim("coles_worker", "true")));
    builder.Services.AddRateLimiter(_ => { });
    builder.Services.AddRequestSecurity();
    builder.Services.Configure<RateLimiterOptions>(limits => limits.AddPolicy("Contribution", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true })));
    builder.Services.AddOptions<RateLimiterOptions>().Configure<IOptions<AuthOptions>>((limits, auth) =>
    {
        foreach (var policy in new[] { AuthEndpoints.RegistrationRatePolicy, AuthEndpoints.SignInRatePolicy })
            limits.AddPolicy(policy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = policy == AuthEndpoints.RegistrationRatePolicy ? auth.Value.RegistrationRequestsPerWindow : auth.Value.SignInRequestsPerWindow,
                    Window = TimeSpan.FromSeconds(policy == AuthEndpoints.RegistrationRatePolicy ? auth.Value.RegistrationWindowSeconds : auth.Value.SignInWindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        limits.AddPolicy(AuthEndpoints.TrialRatePolicy, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = auth.Value.TrialRequestsPerWindow,
                Window = TimeSpan.FromSeconds(auth.Value.TrialWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
        limits.OnRejected = async (context, token) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retry.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            await Results.Problem(statusCode: 429, title: "Too many requests. Please try again later.").ExecuteAsync(context.HttpContext);
        };
    });
    builder.Services.AddOptions<RateLimiterOptions>().Configure<IOptions<ProductImportOptions>>((limits, imports) =>
        limits.AddPolicy(ProductImportEndpoints.SubmissionRatePolicy, context => RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = imports.Value.SubmissionRequestsPerWindow,
                Window = TimeSpan.FromSeconds(imports.Value.SubmissionWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            })));
    builder.Services.AddScoped<ProductImportSubmissionService>();
    builder.Services.AddScoped<ProductImportStatusService>();
    builder.Services.AddScoped<ShoppingListService>();
    builder.Services.AddScoped<CurrentListService>();
    builder.Services.AddExtensionBridge(builder.Configuration);
    builder.Services.AddAiIntegration(builder.Configuration, builder.Environment);
    builder.Services.AddScoped<ProductLibraryService>();
    builder.Services.AddOptions<ResearchOptions>().BindConfiguration("Research").ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddScoped<ResearchEvidenceValidator>();
    builder.Services.AddScoped<ResearchService>();
    builder.Services.AddScoped<WebsitePriceVerificationService>();
    builder.Services.AddSingleton<RetailerPriceVerificationPolicy>();
    builder.Services.AddScoped<McpMutationCoordinator>();
    builder.Services.AddScoped<ShoppingPreferencesService>();
    builder.Services.Configure<UserExtensionOptions>(builder.Configuration.GetSection(UserExtensionOptions.SectionName));
    builder.Services.AddScoped<InStoreShoppingService>();
    builder.Services.AddScoped<UserExtensionImportService>();
    builder.Services.AddScoped<ExtensionProductEvidenceParser>();
    builder.Services.AddScoped<PersonalProductCaptureService>();
    builder.Services.AddScoped<PersonalRetailerComparisonService>();
    builder.Services.AddScoped<PersonalProductRefreshService>();
    builder.Services.AddSingleton<ProductNormalisationService>();
    builder.Services.AddSingleton<ProductMatchingService>();
    builder.Services.AddScoped<ProductService>();
    builder.Services.AddScoped<ShopProductService>();
    builder.Services.AddScoped<PriceService>();
    builder.Services.AddScoped<SourceProductPersistenceService>();
    builder.Services.AddScoped<ProductImportJobService>();
    builder.Services.AddScoped<ProductImportProcessor>();
    builder.Services.AddScoped<RetailerComparisonService>();
    builder.Services.AddScoped<RetailerComparisonPersistenceService>();
    builder.Services.AddOptions<ProductImportOptions>().BindConfiguration(ProductImportOptions.SectionName)
        .ValidateDataAnnotations()
        .Validate(o => o.RenewalSeconds * 2 < o.LeaseSeconds, "Lease duration must exceed twice the renewal interval.")
        .ValidateOnStart();
    builder.Services.AddHostedService<ProductImportWorker>();
    builder.Services.AddScoped<BrandDiscoveryService>();
    builder.Services.AddScoped<BrandDiscoveryProcessor>();
    builder.Services.AddScoped<BrandDiscoveryPersistenceService>();
    builder.Services.AddHostedService<BrandDiscoveryWorker>();
    builder.Services.AddScoped<PackDiscoveryService>();
    builder.Services.AddScoped<PackDiscoveryProcessor>();
    builder.Services.AddScoped<PackDiscoveryPersistenceService>();
    builder.Services.AddHostedService<PackDiscoveryWorker>();
    builder.Services.AddOptions<PriceRefreshOptions>().BindConfiguration(PriceRefreshOptions.SectionName)
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddScoped<PriceRefreshService>();
    builder.Services.AddHostedService<PriceRefreshWorker>();
    // Personal captures complete synchronously. Shared collection must stay off
    // even when legacy worker settings still say Enabled=true.
    builder.Services.AddOptions<ProductImportOptions>().PostConfigure<IOptions<UserExtensionOptions>>((imports, extension) =>
    {
        if (extension.Value.PersonalCapturesEnabled) imports.Enabled = false;
    });
    builder.Services.AddOptions<PriceRefreshOptions>().PostConfigure<IOptions<UserExtensionOptions>>((refresh, extension) =>
    {
        if (extension.Value.PersonalCapturesEnabled) refresh.Enabled = false;
    });
    builder.Services.AddOptions<PriceOptions>().BindConfiguration(PriceOptions.SectionName)
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddSingleton(services => new SafeRetailerConnection(services.GetRequiredService<RetailerCatalog>()));
    builder.Services.AddOptions<RetailerHttpOptions>().BindConfiguration(RetailerHttpOptions.SectionName)
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddHttpClient(RetailerHttpClient.ClientName, client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyShoppingList/0.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
    }).ConfigurePrimaryHttpMessageHandler(services => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 32,
        ConnectCallback = (context, token) => services.GetRequiredService<SafeRetailerConnection>().ConnectAsync(context.DnsEndPoint, token)
    });
    builder.Services.AddScoped<RetailerHttpClient>();
    builder.Services.AddSingleton<ColesProductParser>();
    builder.Services.AddScoped<IShopProductProvider, ColesProductProvider>();
    builder.Services.AddSingleton<WoolworthsProductParser>();
    builder.Services.AddSingleton<myshoppinglist_api.Providers.Aldi.AldiProductParser>();
    builder.Services.AddScoped<IShopProductProvider, WoolworthsProductProvider>();
    builder.Services.AddScoped(services => new RetailerProviderRegistry(services.GetRequiredService<RetailerCatalog>(),
        services.GetServices<IShopProductProvider>()));
    builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Extensions["traceId"] = RequestSecurity.Reference(context.HttpContext);
        if (context.ProblemDetails.Status >= 500)
        {
            context.ProblemDetails.Title = "The service could not complete this request.";
            context.ProblemDetails.Detail = null;
            context.ProblemDetails.Extensions.Remove("exception");
        }
    });
    builder.Services.AddOpenApi();
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services.AddOptions<ReverseProxyOptions>().BindConfiguration("ReverseProxy")
        .Validate(o => o.Valid(), "Configure explicit proxy hosts and a 64-character hexadecimal ingress secret.").ValidateOnStart();
    var developmentLoopbackProxy = builder.Environment.IsDevelopment()
        && builder.Configuration.GetValue<bool>("AiIntegration:Enabled")
        && builder.Configuration.GetValue<bool>("AiIntegration:DevelopmentLoopbackProxy");
    if (developmentLoopbackProxy)
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(IPAddress.Loopback);
            options.KnownProxies.Add(IPAddress.IPv6Loopback);
            options.AllowedHosts.Add(new Uri(builder.Configuration["AiIntegration:Issuer"]!).Host);
        });
    var app = builder.Build();
    app.UseMiddleware<TrustedIngressMiddleware>();
    if (developmentLoopbackProxy) app.UseForwardedHeaders();
    app.UseSocialAuthenticationOrigin();
    app.UseRouting();
    app.UseExceptionHandler(new ExceptionHandlerOptions
    {
        StatusCodeSelector = exception => exception is BadHttpRequestException badRequest
            ? badRequest.StatusCode : StatusCodes.Status500InternalServerError
    });
    app.UseSerilogRequestLogging(options => options.GetLevel = Program.RequestLogLevel);
    // Handle client disconnects before request logging or the exception handler sees them.
    app.Use(Program.HandleRequestCancellationAsync);
    app.UseMiddleware<RequestSecurityMiddleware>();
    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("/openapi/v1.json", "MyShoppingList API v1");
            options.DocumentTitle = "MyShoppingList API";
        });
    }
    else { app.UseHsts(); app.UseHttpsRedirection(); }
    if (app.Services.GetRequiredService<IOptions<OperationsOptions>>().Value.Enabled) app.UseMiddleware<OperationsMiddleware>();
    if (app.Services.GetRequiredService<IOptions<AiIntegrationOptions>>().Value.Enabled) app.UseMiddleware<AiProtocolProtection>();
    app.UseMiddleware<IngressRequestProtection>();
    app.UseAuthentication();
    app.UseAiResourceValidation();
    app.UseAuthorization();
    app.UseMiddleware<CookieRequestProtection>();
    app.UseMiddleware<PersonalCaptureCollectionGuard>();
    app.UseRateLimiter();
    app.MapAuthEndpoints();
    app.MapSocialAuthenticationEndpoints();
    app.MapAccountSecurityEndpoints();
    app.MapAdminAccountEndpoints();
    app.MapAdminProductAlternativeEndpoints();
    app.MapShopLocationEndpoints();
    app.MapAdminHealthEndpoints();
    app.MapOperationsEndpoints();
    app.MapBillingEndpoints();
    app.MapContributionEndpoints();
    app.MapUserExtensionEndpoints();
    app.MapColesExtensionEndpoints();
    app.MapProductImportEndpoints();
    app.MapShoppingListEndpoints();
    app.MapCurrentListEndpoints();
    app.MapExtensionBridgeEndpoints();
    app.MapAiIntegration();
    app.MapResearchEndpoints();
    app.MapWebsitePriceVerificationEndpoints();
    app.MapProductLibraryEndpoints();
    app.MapPackDiscoveryEndpoints();
    app.MapBrandDiscoveryEndpoints();
    app.MapShoppingPreferencesEndpoints();
    app.MapGet("/", () => "MyShoppingList API").ExcludeFromDescription();
    app.Run();
}
catch (Exception exception) when (exception is not HostAbortedException)
{
    Log.Fatal(exception, "MyShoppingList API terminated unexpectedly.");
    throw;
}
finally { Log.CloseAndFlush(); }

public partial class Program
{
    public const string BootstrapConsoleOutputTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] [{SourceContext}] [TraceId:{TraceId}] [RequestId:{RequestId}] {Message:lj}{NewLine}{Exception}";
    public const string BootstrapFileOutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] [TraceId:{TraceId}] [RequestId:{RequestId}] {Message:lj}{NewLine}{Exception}";

    public static async Task<int> RunLegacyProductMigrationApplyAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            // Reject missing, duplicate, mixed-mode and unknown arguments before
            // loading configuration or opening a connection. Acknowledgements
            // record operator responsibility; they do not verify a backup.
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var flags = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < args.Length; index++)
            {
                var arg = args[index];
                if (arg is "--database" or "--schema" or "--plan-hash")
                {
                    if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal)
                        || !values.TryAdd(arg, args[index])) throw new InvalidOperationException("Invalid apply arguments.");
                }
                else if (arg is "--apply-personal-product-migration" or "--backup-verified" or "--writers-stopped")
                {
                    if (!flags.Add(arg)) throw new InvalidOperationException("Duplicate apply flag.");
                }
                else throw new InvalidOperationException("Unknown apply argument.");
            }
            if (values.Count != 3 || flags.Count != 3 || values["--plan-hash"].Length != 64 || !values["--plan-hash"].All(Uri.IsHexDigit))
                throw new InvalidOperationException("Supply the target, reviewed hash and backup/maintenance acknowledgements.");

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
            var configured = builder.Configuration.GetConnectionString("MyShoppingList");
            if (string.IsNullOrWhiteSpace(configured)) throw new InvalidOperationException("Missing database configuration.");
            // Select only the explicitly named schema, quoting it as one PostgreSQL
            // identifier; never replace the configured database with an argument.
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(configured)
            { SearchPath = "\"" + values["--schema"].Replace("\"", "\"\"") + "\"" };
            await using var db = new MyShoppingListDbContext(new DbContextOptionsBuilder<MyShoppingListDbContext>().UseNpgsql(connection.ConnectionString).Options);
            var result = await new LegacyProductMigrationService(db, TimeProvider.System).ApplyAsync(
                values["--database"], values["--schema"], values["--plan-hash"], ct);
            await Console.Out.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(result,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Conversion cancelled. Inspect migration receipts and obtain a fresh preview before retrying.");
            return 2;
        }
        catch (Exception)
        {
            // A connection loss during commit can leave the outcome unknown.
            await Console.Error.WriteLineAsync("Conversion failed or completion is unconfirmed. Check arguments, target, schema readiness, preview and maintenance conditions; inspect receipts before retrying. No schema deployment or feature activation was requested.");
            return 1;
        }
    }

    public static async Task<int> RunLegacyProductMigrationPreviewAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            if (args.Length != 1 || args[0] != "--plan-personal-product-migration")
                throw new InvalidOperationException("The migration command accepts read-only preview only.");
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
            var connection = builder.Configuration.GetConnectionString("MyShoppingList");
            if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("Missing database configuration.");
            await using var db = new MyShoppingListDbContext(new DbContextOptionsBuilder<MyShoppingListDbContext>().UseNpgsql(connection).Options);
            var report = await new LegacyProductMigrationService(db, TimeProvider.System).PreviewAsync(ct);
            await Console.Out.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(report,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
            return report.Conflicts.Length == 0 ? 0 : 3;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Migration preview cancelled. No database changes were requested.");
            return 2;
        }
        catch (Exception)
        {
            await Console.Error.WriteLineAsync("Migration preview unavailable: check the command, database access and existing schema. No migrations or database changes were requested.");
            return 1;
        }
    }

    public static async Task<int> RunLegacyProductAuditAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--audit-personal-products").ToArray());
            builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true).AddEnvironmentVariables();
            var connection = builder.Configuration.GetConnectionString("MyShoppingList");
            if (string.IsNullOrWhiteSpace(connection))
            {
                await Console.Error.WriteLineAsync("Audit unavailable: configure ConnectionStrings:MyShoppingList. No database changes were requested.");
                return 1;
            }
            await using var db = new MyShoppingListDbContext(new DbContextOptionsBuilder<MyShoppingListDbContext>()
                .UseNpgsql(connection).Options);
            var report = await new LegacyProductMigrationAuditService(db, TimeProvider.System).ReadAsync(ct);
            await Console.Out.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(report,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Audit cancelled. No database changes were requested.");
            return 2;
        }
        catch (Exception)
        {
            // Connection errors can contain credentials or internal host details.
            await Console.Error.WriteLineAsync("Audit unavailable: check database access and the existing schema. No migrations or database changes were requested.");
            return 1;
        }
    }

    internal static bool IncludeLogEvent(LogEvent entry) => entry.Level >= LogEventLevel.Error ||
        entry.Level == LogEventLevel.Information &&
        entry.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string name } &&
        name is "myshoppinglist_api.Workers.ProductImportWorker" or
            "myshoppinglist_api.Workers.PriceRefreshWorker" or
            "myshoppinglist_api.Services.ProductImportJobService" or
            "myshoppinglist_api.Services.ProductImportSubmissionService" or
            "myshoppinglist_api.Services.ColesExtensionTaskService" or "myshoppinglist_api.Services.SocialAuthenticationService" or PersonalRetailerComparisonService.LogSource or McpToolAudit.Source ||
        entry.Level == LogEventLevel.Warning && entry.Properties.TryGetValue("SourceContext", out var warningSource)
            && warningSource is ScalarValue { Value: string warningName } && warningName is
                "myshoppinglist_api.Services.OperationalEvents" or "myshoppinglist_api.Services.OperationsMaintenance";

    public static LogEventLevel RequestLogLevel(HttpContext context, double elapsed, Exception? exception) =>
        exception is not null || context.Response.StatusCode >= 500 ? LogEventLevel.Error : LogEventLevel.Debug;

    public static async Task HandleRequestCancellationAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client has gone away. Do not write a response body or label this as a server failure.
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
    }
}
