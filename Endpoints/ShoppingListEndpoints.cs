using System.Globalization;
using System.Security.Claims;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Services;

namespace myshoppinglist_api.Endpoints;

public static class ShoppingListEndpoints
{
    public static void MapShoppingListEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPut("/api/shopping-lists/{listId:long}/items/{itemId:long}/group-choice",
            (long listId, long itemId, ShoppingListGroupChoiceRequest request, HttpContext context,
                myshoppinglist_api.Data.MyShoppingListDbContext db, TimeProvider clock, CancellationToken token) => ListAction(context, async () =>
            {
                await new ShoppingListGroupChoiceService(db, clock).ChooseAsync(AccountId(context), listId, itemId, request, token);
                return Results.NoContent();
            })).RequireAuthorization().RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy);
        routes.MapPut("/api/shopping-lists/{listId:long}/items/{itemId:long}/substitutions/{shopId:long}",
            (long listId, long itemId, long shopId, ShoppingListSubstitutionRequest request, HttpContext context,
                myshoppinglist_api.Data.MyShoppingListDbContext db, TimeProvider clock, CancellationToken token) => ListAction(context, async () =>
            {
                await new ShoppingListSubstitutionService(db, clock).ChangeAsync(AccountId(context), listId, itemId, shopId, request, token);
                return Results.NoContent();
            })).RequireAuthorization().RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy);
        routes.MapPost("/api/shopping-lists/{listId:long}/items/{itemId:long}/retry-comparison",
            (long listId, long itemId, HttpContext context, myshoppinglist_api.Data.MyShoppingListDbContext db,
                TimeProvider clock, CancellationToken token) => ListAction(context, async () => Results.Ok(
                    await new ShoppingListComparisonRetryService(db, clock).RetryAsync(AccountId(context), listId, itemId, token))))
            .RequireAuthorization().RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy);
        routes.MapGet("/api/shopping-lists/manage", (HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => Results.Ok(await service.ManageAsync(AccountId(context), token)))).RequireAuthorization();
        routes.MapPost("/api/shopping-lists", (ShoppingListCreateRequest request, HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => Results.Ok(await service.CreateAsync(AccountId(context), request, context.Request.Headers["X-Client-Timezone"].ToString(), token)))).RequireAuthorization();
        routes.MapPost("/api/shopping-lists/{listId:long}/archive", (long listId, ShoppingListActionRequest request, HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => { await service.ChangeListAsync(AccountId(context), listId, request, true, token); return Results.NoContent(); })).RequireAuthorization();
        routes.MapDelete("/api/shopping-lists/{listId:long}", (long listId, [Microsoft.AspNetCore.Mvc.FromBody] ShoppingListActionRequest request, HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => { await service.ChangeListAsync(AccountId(context), listId, request, false, token); return Results.NoContent(); })).RequireAuthorization();
        routes.MapGet("/api/shopping-lists/history", (HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => Results.Ok(await service.HistoryAsync(AccountId(context), token)))).RequireAuthorization();
        routes.MapGet("/api/shopping-lists/{listId:long}/history", (long listId, HttpContext context, ShoppingListService service, CancellationToken token) =>
            ListAction(context, async () => Results.Ok(await service.HistoryDetailAsync(AccountId(context), listId, token)))).RequireAuthorization();
        routes.MapPost("/api/shopping-lists/{listId:long}/refresh-prices", (long listId,
            HttpContext context, PriceRefreshService service, CancellationToken token) =>
            RefreshAsync(listId, null, context, service, token))
            .RequireAuthorization().RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy).WithTags("Shopping lists");
        routes.MapPost("/api/shopping-lists/{listId:long}/items/{itemId:long}/refresh-prices", (long listId, long itemId,
            HttpContext context, PriceRefreshService service, CancellationToken token) =>
            RefreshAsync(listId, itemId, context, service, token))
            .RequireAuthorization().RequireRateLimiting(ProductImportEndpoints.SubmissionRatePolicy).WithTags("Shopping lists");
        routes.MapGet("/api/shopping-lists/{listId:long}/plan", async (long listId, HttpContext context, ShoppingListService service, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var plan = await service.PlanAsync(AccountId(context), listId, token);
            return plan is null ? Results.Problem(statusCode: 404, title: "The shopping list was not found.") : Results.Ok(plan);
        }).RequireAuthorization().WithTags("Shopping lists");
        routes.MapDelete("/api/shopping-lists/{listId:long}/items/{itemId:long}", async (long listId, long itemId,
            [Microsoft.AspNetCore.Mvc.FromBody] ShoppingListItemDeleteRequest request, HttpContext context, ShoppingListService service, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var result = await service.DeleteAsync(AccountId(context), listId, itemId, request, token);
            return result.StatusCode == 204 ? Results.NoContent() : Results.Problem(statusCode: result.StatusCode, title: result.Message);
        }).RequireAuthorization().WithTags("Shopping lists");
        routes.MapPost("/api/shopping-lists/default", async (HttpContext context, ShoppingListService service, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var id = await service.EnsureDefaultAsync(AccountId(context), token, context.Request.Headers["X-Client-Timezone"].ToString());
            return id.HasValue ? Results.Ok(new { shoppingListId = id.Value })
                : Results.Problem(statusCode: 401, title: "Your session is unavailable.");
        }).RequireAuthorization().WithTags("Shopping lists");
        routes.MapGet("/api/shopping-lists", async (HttpContext context, InStoreShoppingService service, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ListsAsync(AccountId(context), token));
        }).RequireAuthorization().WithTags("Shopping lists");
        routes.MapGet("/api/shopping-lists/{listId:long}/in-store", async (long listId, HttpContext context, InStoreShoppingService service, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var detail = await service.DetailAsync(AccountId(context), listId, token);
            return detail is null ? Results.Problem(statusCode: 404, title: "The shopping list was not found.") : Results.Ok(detail);
        }).RequireAuthorization().WithTags("Shopping lists");
        routes.MapGet("/api/shopping-lists/{listId:long}/items", ReadAsync).RequireAuthorization()
            .WithTags("Shopping lists").Produces<ShoppingListItemPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(404);
        routes.MapPut("/api/shopping-lists/{listId:long}/items/{itemId:long}", UpdateAsync).RequireAuthorization()
            .WithTags("Shopping lists").Produces<ShoppingListItemResponse>().ProducesProblem(400).ProducesProblem(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
    }
    private static async Task<IResult> RefreshAsync(long listId, long? itemId, HttpContext context,
        PriceRefreshService service, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (listId <= 0 || itemId <= 0) return Results.Problem(statusCode: 400, title: "Invalid list or item.");
        var result = await service.RequestRefreshAsync(AccountId(context), listId, itemId,
            context.Request.Headers["X-Client-Timezone"].ToString(), token);
        return result is null ? Results.Problem(statusCode: 404, title: "The shopping list or item was not found.") : Results.Ok(result);
    }
    private static long AccountId(HttpContext context) => long.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
    private static async Task<IResult> ListAction(HttpContext context, Func<Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await action(); }
        catch (UserImportException error) { return Results.Problem(statusCode: error.Status, title: error.Message); }
    }
    private static async Task<IResult> ReadAsync(long listId, long? beforeId, int? pageSize, bool? includeHidden,
        bool? includePurchased, HttpContext context, ShoppingListService service, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var size = pageSize ?? 20;
        if (size is < 1 or > 50 || beforeId <= 0) return Results.Problem(statusCode: 400, title: "Invalid pagination parameters.");
        var result = await service.ReadAsync(AccountId(context), listId, beforeId, size, includeHidden ?? false, includePurchased ?? true, token);
        return result is null ? Results.Problem(statusCode: 404, title: "The shopping list was not found.") : Results.Ok(result);
    }
    private static async Task<IResult> UpdateAsync(long listId, long itemId, ShoppingListItemUpdateRequest request,
        HttpContext context, ShoppingListService service, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var result = await service.UpdateAsync(AccountId(context), listId, itemId, request, token);
        return result.Item is null ? Results.Problem(statusCode: result.StatusCode, title: result.Message) : Results.Ok(result.Item);
    }
}
