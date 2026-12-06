using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers.Coles;
using myshoppinglist_api.Providers.Woolworths;
using myshoppinglist_api.Providers.Aldi;
using myshoppinglist_api.Providers.Http;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Security;
using MatchType = myshoppinglist_api.Models.MatchType;

namespace myshoppinglist_api.Services;

public sealed class WebsitePriceVerificationService(MyShoppingListDbContext db, TimeProvider clock,
    ProductUrlValidator urls, RetailerHttpClient http, ColesProductParser coles, WoolworthsProductParser woolworths,
    AldiProductParser aldi, RetailerPriceVerificationPolicy policy, ProductMatchingService matching,
    ShopProductService mappings, PriceService prices)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<WebsitePriceVerificationResult> ReadAsync(long account, Guid id, CancellationToken ct)
    {
        await Account(account, ct);
        var row = await db.WebsitePriceVerifications.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id && v.UserAccountId == account, ct)
            ?? throw new UserImportException(404, "Price check was not found.");
        var result = JsonSerializer.Deserialize<WebsitePriceVerificationResult>(row.ResultJson, Json)!;
        return row.Status == "Checking" && row.CreatedAt < clock.GetUtcNow().UtcDateTime.AddMinutes(-2)
            ? result with { Status = "Interrupted", Message = "This check did not finish. Start a new check; no price was confirmed." } : result;
    }

    public async Task<WebsitePriceVerificationResult> CheckAsync(long account, WebsitePriceVerificationRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.ListId <= 0 || request.ItemId <= 0 || request.ExpectedUpdatedDate == default || request.ExpectedUpdatedDate.Kind != DateTimeKind.Utc
            || request.Url?.Length > 2048 || request.CandidateId is null && string.IsNullOrWhiteSpace(request.Url))
            throw new UserImportException(400, "Choose a list item and a retailer product URL or research candidate.");
        var inputHash = Hash(JsonSerializer.Serialize(request, Json));
        db.ChangeTracker.Clear();
        WebsitePriceVerification row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"website-price:" + account}, 0))", ct);
            await Account(account, ct);
            var previous = await db.WebsitePriceVerifications.AsNoTracking().SingleOrDefaultAsync(v => v.UserAccountId == account && v.RequestId == request.RequestId, ct);
            if (previous is not null)
            {
                if (previous.InputHash != inputHash) throw new UserImportException(409, "This request ID was used with different information.");
                return (await ReadAsync(account, previous.Id, ct)) with { Replayed = true };
            }
            var item = await Target(account, request, ct);
            string? rawUrl = request.Url;
            if (request.CandidateId is { } candidateId)
            {
                var candidate = await db.ResearchCandidates.AsNoTracking().SingleOrDefaultAsync(c => c.Id == candidateId && c.UserAccountId == account, ct)
                    ?? throw new UserImportException(404, "Research candidate was not found.");
                if (candidate.Validation != "AcceptedUnverified" || candidate.SelectedProductId != item.ProductId)
                    throw new UserImportException(409, "Choose and add this candidate to the target list before checking its price.");
                var report = JsonSerializer.Deserialize<ResearchCandidateInput>(candidate.ReportJson, Json)!;
                if (rawUrl is not null && rawUrl != report.Url) throw new UserImportException(400, "The URL disagrees with the research candidate.");
                rawUrl = report.Url;
            }
            var valid = urls.Validate(rawUrl);
            if (!valid.IsValid || valid.Retailer!.Code is not ("coles" or "woolworths" or "aldi")
                || ResearchEvidenceValidator.ProductCode(valid.Retailer.Code, valid.ProductUrl!) is null)
                throw new UserImportException(400, "Use a Coles, Woolworths or ALDI product page URL.");
            var canonical = new UriBuilder(valid.ProductUrl!) { Query = "", Fragment = "" }.Uri.AbsoluteUri;
            await Allowed(account, valid.Retailer.Code, ct);
            row = new() { Id = Guid.NewGuid(), UserAccountId = account, RequestId = request.RequestId,
                InputHash = inputHash, ListId = request.ListId, ItemId = request.ItemId, CandidateId = request.CandidateId,
                ExpectedUpdatedDate = request.ExpectedUpdatedDate, Url = canonical, Retailer = valid.Retailer.Code,
                CreatedAt = clock.GetUtcNow().UtcDateTime, PolicyVersion = RetailerPriceVerificationPolicy.Version };
            row.ResultJson = JsonSerializer.Serialize(new WebsitePriceVerificationResult(row.Id, "Checking", "Checking the chosen retailer page.", row.Url, row.CreatedAt), Json);
            db.WebsitePriceVerifications.Add(row);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        // No database transaction or user row lock spans retailer transport.
        try
        {
            using var networkBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            networkBudget.CancelAfter(TimeSpan.FromSeconds(12));
            ProviderResult<RetailerPage> fetched;
            try { fetched = await http.GetPageAsync(new(row.Url), row.Retailer, networkBudget.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return await Finish(row.Id, "Unavailable", "The retailer did not respond in time. No price was confirmed.", ct); }
            if (fetched is ProviderResult<RetailerPage>.Failure error)
                return await Finish(row.Id, "Unavailable", error.Error.Message, ct);
            var page = ((ProviderResult<RetailerPage>.Success)fetched).Value;
            if (new UriBuilder(page.Url) { Query = "", Fragment = "" }.Uri.AbsoluteUri != row.Url)
                return await Finish(row.Id, "Conflict", "The retailer redirected to a different product URL. Review it before checking again.", ct);
            var parsed = row.Retailer switch
            {
                "coles" => await coles.ParseAsync(page, ct),
                "woolworths" => await woolworths.ParseAsync(page, ct),
                _ => await aldi.ParsePageAsync(page, ct)
            };
            if (parsed is ProviderResult<ExtractedShopProduct>.Failure failure)
                return await Finish(row.Id, "Unavailable", failure.Error.Message, ct, responseHash: Hash(page.Html));
            var source = ((ProviderResult<ExtractedShopProduct>.Success)parsed).Value;
            var offer = source.Offer is ProviderResult<ShopProductOffer>.Success success
                ? await policy.ApplyAsync(page, source, success.Value, ct) : null;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await ProductService.LockCatalogueAsync(db, ct);
            var item = await Target(account, request, ct, lockRows: true);
            var shop = await Allowed(account, row.Retailer, ct);
            var receipt = await db.WebsitePriceVerifications.SingleAsync(v => v.Id == row.Id && v.UserAccountId == account, ct);
            var result = new WebsitePriceVerificationResult(row.Id, "MissingPrice", "The product was observed, but no eligible price was found.",
                row.Url, row.CreatedAt, page.CheckedDate.UtcDateTime, source.Identity, offer?.Price,
                offer?.Currency ?? "AUD", offer?.PriceScope.ToString() ?? "Unknown", offer?.SpecialDescription);
            var targetIdentity = ProductMatchingService.Identity(item.Product);
            var match = matching.Match(targetIdentity, source.Identity);
            if (match.Type != MatchType.Exact)
                result = result with { Status = match.Contradiction ? "IdentityConflict" : "IdentityIncomplete",
                    Message = IdentityExplanation(targetIdentity, source.Identity, match.Contradiction)
                        + (offer?.PriceScope == PriceScope.Unknown ? " Price location or delivery scope is also unconfirmed." : "") };
            else if (offer is not null && RetailerPriceVerificationPolicy.Eligible(offer))
            {
                var known = await mappings.FindPersonalAsync(account, shop.Id, source, ct);
                if (known.Any(m => m.ProductId != item.ProductId) || known.Count > 1)
                    result = result with { Status = "IdentityConflict", Message = "This retailer product is already mapped differently. No mapping was merged." };
                else
                {
                    var mapping = mappings.Save(shop, item.Product, known.SingleOrDefault(), source, 100);
                    mapping.MatchType = MatchType.Exact;
                    await db.SaveChangesAsync(ct);
                    var provenance = new ContributionObservation { UserAccountId = account, Source = "WebsitePriceCheck", Url = row.Url,
                        CollectedAt = page.CheckedDate.UtcDateTime, ReceivedAt = clock.GetUtcNow().UtcDateTime, Outcome = "Accepted" };
                    db.ContributionObservations.Add(provenance);
                    await db.SaveChangesAsync(ct);
                    receipt.MappingId = mapping.Id; receipt.ContributionObservationId = provenance.Id;
                    receipt.Status = "Saving"; receipt.EvidenceJson = JsonSerializer.Serialize(offer);
                    await db.SaveChangesAsync(ct);
                    var saved = await prices.SaveWebsiteVerifiedAsync(account, mapping, offer, receipt.Id, ct);
                    if (saved.Status == Services.Models.PriceUpdateStatus.InvalidOffer) throw new UserImportException(409, "The observation changed before saving. Start a new check.");
                    result = result with { Status = saved.Status == Services.Models.PriceUpdateStatus.OlderObservation ? "Superseded" : "Saved",
                        IncludedInComparison = saved.Status != Services.Models.PriceUpdateStatus.OlderObservation,
                        Message = saved.Status == Services.Models.PriceUpdateStatus.OlderObservation ? "A newer saved observation was preserved." : "Saved a private online price observation. Prices and availability may change." };
                }
            }
            else if (offer is not null) result = result with { Status = "NotComparable", Message = offer.PriceScope == PriceScope.Unknown
                ? "Price observed, but its location or delivery scope is unconfirmed. It is excluded from basket totals; no price was saved."
                : "Price observed; availability or offer conditions are not sufficiently established for basket totals. No price was saved." };
            receipt.ResponseHash = Hash(page.Html);
            Complete(receipt, result);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (UserImportException e) { db.ChangeTracker.Clear(); return await Finish(row.Id, "Conflict", e.Message, CancellationToken.None); }
        catch (OperationCanceledException) { db.ChangeTracker.Clear(); await Finish(row.Id, "Interrupted", "Check interrupted. No new price was confirmed; reload the receipt before retrying.", CancellationToken.None); throw; }
        catch (Exception e) when (e is System.Text.RegularExpressions.RegexMatchTimeoutException or JsonException or DbUpdateException)
        { db.ChangeTracker.Clear(); return await Finish(row.Id, "Unavailable", "The check could not be completed. Start a new check after reviewing the item.", CancellationToken.None); }
    }

    private static string IdentityExplanation(ProductIdentity target, ProductIdentity source, bool contradiction)
    {
        var normalisation = new ProductNormalisationService();
        var a = normalisation.Normalise(target); var b = normalisation.Normalise(source);
        var differences = new List<string>(); var missing = new List<string>();
        void Field(string label, object? first, object? second)
        {
            if (first is null || second is null) missing.Add(label);
            else if (!Equals(first, second)) differences.Add(label);
        }
        Field("barcode", a.GTIN, b.GTIN); Field("brand", a.Brand, b.Brand); Field("variant", a.Variant, b.Variant);
        Field("pack count", a.PackQuantity, b.PackQuantity); Field("pack size", a.PackSize, b.PackSize);
        Field("pack unit", a.PackUnit, b.PackUnit);
        return (contradiction ? "The retailer and list item have conflicting identity evidence. " : "There is not enough evidence for an exact product match. ")
            + (differences.Count > 0 ? "Different fields: " + string.Join(", ", differences) + ". " : "")
            + (missing.Count > 0 ? "Missing on one or both records: " + string.Join(", ", missing) + ". " : "")
            + "Review the product details before checking again. No price was saved.";
    }

    private async Task Account(long account, CancellationToken ct)
    {
        if (!await db.UserAccounts.AnyAsync(a => a.Id == account && a.IsActive && !a.IsTrial, ct))
            throw new UserImportException(403, "Sign in with an active registered account.");
    }
    private async Task<ShoppingListProduct> Target(long account, WebsitePriceVerificationRequest r, CancellationToken ct, bool lockRows = false)
    {
        if (lockRows)
        {
            await db.UserAccounts.FromSqlInterpolated($"SELECT * FROM \"UserAccounts\" WHERE \"Id\" = {account} FOR UPDATE").LoadAsync(ct);
            await db.ShoppingLists.FromSqlInterpolated($"SELECT * FROM \"ShoppingLists\" WHERE \"Id\" = {r.ListId} AND \"UserAccountId\" = {account} FOR UPDATE").LoadAsync(ct);
            await db.ShoppingListProducts.FromSqlInterpolated($"SELECT * FROM \"ShoppingListProducts\" WHERE \"Id\" = {r.ItemId} AND \"ShoppingListId\" = {r.ListId} FOR UPDATE").LoadAsync(ct);
        }
        await Account(account, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var item = await db.ShoppingListProducts.Include(i => i.Product).SingleOrDefaultAsync(i => i.Id == r.ItemId
            && i.ShoppingListId == r.ListId && i.ShoppingList.UserAccountId == account && !i.ShoppingList.IsArchived
            && (i.ShoppingList.ExpiresDate == null || i.ShoppingList.ExpiresDate > now)
            && i.Product.UserAccountId == account && !i.Product.IsDeleted && !i.IsHidden && !i.IsPurchased, ct)
            ?? throw new UserImportException(404, "Choose an active item in your own list.");
        if (item.UpdatedDate != r.ExpectedUpdatedDate) throw new UserImportException(409, "This item changed. Reload it before checking.");
        return item;
    }
    private async Task<Shop> Allowed(long account, string retailer, CancellationToken ct)
    {
        var shop = await db.Shops.SingleOrDefaultAsync(s => s.Code == retailer && s.IsActive, ct)
            ?? throw new UserImportException(409, "This retailer is unavailable.");
        if (!await ShoppingPreferencesService.AllowsAsync(db, account, shop.Id, ct)) throw new UserImportException(409, "This retailer is disabled in My Stores.");
        return shop;
    }
    private void Complete(WebsitePriceVerification row, WebsitePriceVerificationResult result)
    { row.Status = result.Status; row.CompletedAt = clock.GetUtcNow().UtcDateTime; row.ResultJson = JsonSerializer.Serialize(result, Json); }
    private async Task<WebsitePriceVerificationResult> Finish(Guid id, string status, string message, CancellationToken ct, string responseHash = "")
    {
        var row = await db.WebsitePriceVerifications.SingleAsync(v => v.Id == id, ct);
        if (row.CompletedAt is not null) return JsonSerializer.Deserialize<WebsitePriceVerificationResult>(row.ResultJson, Json)!;
        var result = new WebsitePriceVerificationResult(row.Id, status, message, row.Url, row.CreatedAt);
        row.ResponseHash = responseHash; Complete(row, result); await db.SaveChangesAsync(ct); return result;
    }
}
