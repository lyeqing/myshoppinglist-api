using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Services;

namespace myshoppinglist_api.Endpoints;

public static class WebsitePriceVerificationEndpoints
{
    public static void MapWebsitePriceVerificationEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/website-price-verifications").RequireAuthorization();
        group.MapPost("", (WebsitePriceVerificationRequest r, HttpContext c, WebsitePriceVerificationService s, CancellationToken ct)
            => Handle(c, account => s.CheckAsync(account, r, ct)))
            .WithMetadata(new RequestSizeLimitAttribute(8192)).RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy);
        group.MapGet("/{id:guid}", (Guid id, HttpContext c, WebsitePriceVerificationService s, CancellationToken ct)
            => Handle(c, account => s.ReadAsync(account, id, ct)));
    }
    private static async Task<IResult> Handle(HttpContext c, Func<long, Task<WebsitePriceVerificationResult>> action)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(c.User.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var account))
            return Results.Unauthorized();
        if (c.Request.Headers.TryGetValue("X-MyShoppingList-Account", out var expected)
            && (expected.Count != 1 || expected.ToString() != account.ToString(CultureInfo.InvariantCulture)))
            return Results.Problem(statusCode: 409, title: "Your account changed. Reload before checking prices.");
        try { return Results.Ok(await action(account)); }
        catch (UserImportException e) { return Results.Problem(statusCode: e.Status, title: e.Message); }
    }
}
