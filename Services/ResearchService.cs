using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Contracts;
using myshoppinglist_api.Data;
using myshoppinglist_api.Mcp;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Security;
using MatchType = myshoppinglist_api.Models.MatchType;

namespace myshoppinglist_api.Services;

public sealed class ResearchService(MyShoppingListDbContext db, TimeProvider clock, ResearchEvidenceValidator validator,
    ProductUrlValidator urls, ProductMatchingService matching, ProductService products, ShopProductService mappings,
    ProductLibraryService library, McpMutationCoordinator commands, IOptions<ResearchOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task Account(long account, CancellationToken ct)
    {
        if (!await db.UserAccounts.AnyAsync(a => a.Id == account && a.IsActive && !a.IsTrial, ct))
            throw new UserImportException(403, "Sign in with an active registered account to use research.");
    }

    public async Task<ResearchJobSummary[]> JobsAsync(long account, CancellationToken ct)
    {
        await Account(account, ct);
        return await db.ResearchJobs.AsNoTracking().Where(j => j.UserAccountId == account).OrderByDescending(j => j.CreatedAt)
            .Take(50).Select(j => new ResearchJobSummary(j.Id, j.Query, j.Status, j.CreatedAt,
                db.ResearchIssues.Count(i => i.ResearchJobId == j.Id && i.UserAccountId == account && i.Status == "Open"))).ToArrayAsync(ct);
    }

    public Task<McpMutationResult> SubmitAsync(long account, ResearchSubmission request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 500
            || request.WorkflowVersion is not (ResearchWorkflow.Version or ResearchWorkflow.PreviousVersion) || request.Candidates is null || request.Candidates.Length > 20
            || request.Issues?.Length > 20 || request.Candidates.Length == 0 && (request.Issues?.Length ?? 0) == 0
            || request.Candidates.Any(r => r is null || string.IsNullOrWhiteSpace(r.Key) || r.Key.Length > 80
                || string.IsNullOrWhiteSpace(r.Retailer) || r.Retailer.Length > 40 || r.Url is null
                || JsonSerializer.SerializeToUtf8Bytes(r, Json).Length > 10000)
            || request.Candidates.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != request.Candidates.Length
            || JsonSerializer.SerializeToUtf8Bytes(request, Json).Length > 60000)
            throw new ResearchValidationException("submission", "Use the current workflow version, a UUID requestId, a query of 1–500 characters and at most 20 uniquely keyed candidates and 20 issues within 60000 bytes.");
        for (var index = 0; index < (request.Issues?.Length ?? 0); index++)
        {
            var issue = request.Issues![index];
            if (issue is null || issue.Retailer is not ("coles" or "woolworths" or "aldi" or "iga" or "foodland"))
                throw new ResearchValidationException($"issues[{index}].retailer", "Choose a supported retailer.", ["coles", "woolworths", "aldi", "iga", "foodland"]);
            if (!ResearchWorkflow.IssueCodes.Contains(issue.Code))
                throw new ResearchValidationException($"issues[{index}].code", "Choose a supported issue code. Correct the submission and use a new requestId.", ResearchWorkflow.IssueCodes.ToArray());
            if (string.IsNullOrWhiteSpace(issue.Detail) || issue.Detail.Length > 1000)
                throw new ResearchValidationException($"issues[{index}].detail", "Provide a factual explanation of 1–1000 characters.");
        }
        return commands.ExecuteAsync(account, request.RequestId, "submit_product_research", request, async () =>
        {
            await Account(account, ct);
            // Validate after receipt lookup so a retry still works if the mapping is later removed.
            for (var index = 0; index < (request.Issues?.Length ?? 0); index++)
            {
                var issue = request.Issues![index];
                if (issue.MappingId is not { } id) continue;
                if (issue.Code != "retailer_inaccessible" || id <= 0 ||
                    !await db.ShopProducts.AnyAsync(m => m.Id == id && m.UserAccountId == account &&
                        m.Product.UserAccountId == account && !m.Product.IsDeleted && m.IsActive &&
                        m.Shop.IsActive && m.Shop.Code == issue.Retailer, ct))
                    throw new ResearchValidationException($"issues[{index}].mappingId",
                        "Use the matching refresh task mappingId for retailer_inaccessible only.");
            }
            var now = clock.GetUtcNow().UtcDateTime;
            var job = new ResearchJob { Id = Guid.NewGuid(), UserAccountId = account, Query = request.Query.Trim(),
                WorkflowVersion = request.WorkflowVersion, CreatedAt = now };
            db.ResearchJobs.Add(job);
            var issues = new Dictionary<(string, string, string), ResearchIssue>();
            void Issue(string retailer, string code, string detail, string target = "") => issues.TryAdd((retailer, code, target), new()
            { Id = Guid.NewGuid(), UserAccountId = account, ResearchJobId = job.Id, Retailer = retailer,
                Code = code, Detail = detail, Target = target });
            var accepted = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in request.Candidates)
            {
                var errors = validator.Validate(input).ToList();
                var shop = await db.Shops.AsNoTracking().SingleOrDefaultAsync(s => s.Code == input.Retailer && s.IsActive, ct);
                if (shop is null || !await ShoppingPreferencesService.AllowsAsync(db, account, shop.Id, ct)) errors.Add("retailer_not_enabled");
                if (input.ShopLocationId is { } location && !await db.ShopLocations.AnyAsync(l => l.Id == location && l.IsActive && l.ShopId == (shop == null ? 0 : shop.Id), ct))
                    errors.Add("invalid_location");
                if (input.RelatedProductId is { } related)
                {
                    var original = await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == related && p.UserAccountId == account && !p.IsDeleted, ct);
                    if (original is null) errors.Add("related_product_unavailable");
                    else if (input.Identity is not null && errors.Count == 0)
                    {
                        var identity = ProductMatchingService.Identity(original);
                        if (input.Match == "exact" && matching.Match(identity, input.Identity).Type != MatchType.Exact) errors.Add("exact_match_not_supported");
                        if (input.Match == "different_package" && !new ProductFamilyMatchingService().IsDifferentSize(identity, input.Identity)) errors.Add("package_match_not_supported");
                        if (input.Match == "alternative" && !new BrandSuggestionMatchingService().IsSuggestion(identity, input.Identity)) errors.Add("alternative_not_supported");
                    }
                }
                var validUrl = urls.Validate(input.Url);
                var report = validUrl.IsValid ? input with { Url = new UriBuilder(validUrl.ProductUrl!) { Query = "", Fragment = "" }.Uri.AbsoluteUri } : input;
                if (!seen.Add(report.Url)) errors.Add("duplicate_candidate");
                var acceptedCandidate = errors.Count == 0;
                if (acceptedCandidate) accepted++;
                db.ResearchCandidates.Add(new() { Id = Guid.NewGuid(), UserAccountId = account, ResearchJobId = job.Id,
                    Key = input.Key, ReportJson = JsonSerializer.Serialize(report, Json), Validation = acceptedCandidate ? "AcceptedUnverified" : "Rejected",
                    IssuesJson = JsonSerializer.Serialize(errors, Json) });
                Issue(input.Retailer, acceptedCandidate ? input.Price.HasValue ? "price_unverified" : "price_unavailable" : "candidate_rejected",
                    acceptedCandidate ? input.Price.HasValue
                        ? "Review the source and customer choice. AI-found prices retain their source and date and contribute to totals when their saved option is chosen."
                        : "No price was supplied. You can select the product without a price or research the retailer again."
                        : "Candidate rejected: " + string.Join(", ", errors), input.Key);
                if (acceptedCandidate && input.Price.HasValue && ResearchEvidenceValidator.UnitPrice(input).Value is null)
                    Issue(input.Retailer, "missing_unit_information", "Package evidence is insufficient for a comparable unit price. Check the source; do not infer the missing quantity.", input.Key);
            }
            foreach (var issue in request.Issues ?? [])
            {
                Issue(issue.Retailer, issue.Code, issue.Detail, issue.MappingId is { } id ? MappingTarget(id) : "");
            }
            job.Status = accepted == 0 ? "Failed" : accepted < request.Candidates.Length || request.Issues?.Length > 0 ? "PartiallyCompleted" : "AwaitingSelection";
            db.ResearchIssues.AddRange(issues.Values);
            await db.SaveChangesAsync(ct);
            return new(1, "submitted", request.RequestId.ToString(), false, ResearchJobId: job.Id.ToString());
        }, ct);
    }

    public async Task<ResearchReview> ReviewAsync(long account, Guid id, CancellationToken ct)
    {
        await Account(account, ct);
        var job = await db.ResearchJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.UserAccountId == account, ct)
            ?? throw new UserImportException(404, "Research was not found.");
        var candidates = await db.ResearchCandidates.AsNoTracking().Where(c => c.ResearchJobId == id && c.UserAccountId == account).OrderBy(c => c.Key).ToArrayAsync(ct);
        var issues = await db.ResearchIssues.AsNoTracking().Where(i => i.ResearchJobId == id && i.UserAccountId == account).OrderBy(i => i.Retailer).ThenBy(i => i.Code).ToArrayAsync(ct);
        var candidateIds = candidates.Select(c => c.Id).ToArray();
        var checks = await db.WebsitePriceVerifications.AsNoTracking().Where(v => v.UserAccountId == account
            && v.CandidateId != null && candidateIds.Contains(v.CandidateId.Value) && v.CompletedAt != null)
            .OrderByDescending(v => v.CreatedAt).ToArrayAsync(ct);
        return new(job.Id, job.Query, job.WorkflowVersion, job.Status, job.CreatedAt, candidates.Select(c =>
        {
            var report = JsonSerializer.Deserialize<ResearchCandidateInput>(c.ReportJson, Json)!;
            var unit = c.Validation == "AcceptedUnverified" ? ResearchEvidenceValidator.UnitPrice(report) : (null, (string?)null);
            return new ResearchCandidateView(c.Id, report, c.Validation, JsonSerializer.Deserialize<string[]>(c.IssuesJson, Json)!,
                "Unverified AI report", unit.Item1, unit.Item2, c.SelectedProductId,
                checks.FirstOrDefault(v => v.CandidateId == c.Id) is { } check
                    ? JsonSerializer.Deserialize<WebsitePriceVerificationResult>(check.ResultJson, Json) : null);
        }).ToArray(), issues.Select(i => new ResearchIssueView(i.Id, i.Retailer, i.Code, i.Detail, i.Status, i.Revision, i.Resolution, i.Target)).ToArray());
    }

    // Read selected reports in one account-scoped batch. Keep this separate from ShopProductPrices.
    public static async Task<Dictionary<long, ShoppingListResearchReport[]>> ReadSelectedReportsAsync(
        MyShoppingListDbContext db, long account, long[] productIds, CancellationToken ct)
    {
        if (productIds.Length == 0) return [];
        var selected = await (from candidate in db.ResearchCandidates.AsNoTracking()
            join job in db.ResearchJobs.AsNoTracking() on candidate.ResearchJobId equals job.Id
            join product in db.Products.AsNoTracking() on candidate.SelectedProductId equals (long?)product.Id
            where candidate.UserAccountId == account && job.UserAccountId == account
                && product.UserAccountId == account && !product.IsDeleted
                && productIds.Contains(product.Id) && candidate.Validation == "AcceptedUnverified"
            orderby job.CreatedAt descending, candidate.Id descending
            select new { Candidate = candidate, job.CreatedAt, job.Query, ProductId = product.Id }).ToArrayAsync(ct);
        var allowed = ShoppingPreferencesService.AllowedShops(db, account).Select(shop => shop.Id);
        var mappings = await db.ShopProducts.AsNoTracking().Where(mapping => productIds.Contains(mapping.ProductId)
            && mapping.UserAccountId == account && mapping.IsActive && mapping.Shop.IsActive && allowed.Contains(mapping.ShopId))
            .Select(mapping => new { mapping.ProductId, mapping.ProductUrl, Retailer = mapping.Shop.Code }).ToArrayAsync(ct);
        var reports = selected.Select(row => new { row.Candidate, row.CreatedAt, row.Query, row.ProductId,
                Report = JsonSerializer.Deserialize<ResearchCandidateInput>(row.Candidate.ReportJson, Json)! })
            .Where(row => mappings.Any(mapping => mapping.ProductId == row.ProductId
                && mapping.Retailer == row.Report.Retailer && mapping.ProductUrl == row.Report.Url)).ToArray();
        var locationIds = reports.Where(row => row.Report.ShopLocationId.HasValue)
            .Select(row => row.Report.ShopLocationId!.Value).Distinct().ToArray();
        var locations = await db.ShopLocations.AsNoTracking()
            .Where(location => locationIds.Contains(location.Id) && location.IsActive && location.Shop.IsActive)
            .Select(location => new { location.Id, location.Name, Retailer = location.Shop.Code }).ToArrayAsync(ct);
        return reports
            .GroupBy(row => row.ProductId).ToDictionary(group => group.Key, group => group
                .DistinctBy(row => (row.Report.Url, row.Report.ShopLocationId))
                .Select(row => {
                    var unit = ResearchEvidenceValidator.UnitPrice(row.Report);
                    return new ShoppingListResearchReport(row.Candidate.Id, row.Candidate.ResearchJobId,
                        row.Report.Retailer, row.Report.Url, row.Report.Price, row.Report.Currency,
                        row.Report.ObservedAt, row.CreatedAt, row.Report.PriceScope,
                        row.Report.ShopLocationId?.ToString(CultureInfo.InvariantCulture), row.Report.Match,
                        row.Report.Evidence, unit.Value, unit.Basis, row.Query, row.Report.Identity.Name,
                        row.Report.Identity.PackSize is { } size && row.Report.Identity.PackUnit is { } packUnit
                            ? $"{(row.Report.Identity.PackQuantity is > 1 ? row.Report.Identity.PackQuantity + " × " : "")}{size.ToString("0.####", CultureInfo.InvariantCulture)} {packUnit}"
                            : row.Report.Identity.PackQuantity is { } count ? $"{count} units per package" : null,
                        locations.FirstOrDefault(location => location.Id == row.Report.ShopLocationId
                            && location.Retailer == row.Report.Retailer)?.Name);
                }).ToArray());
    }

    public Task<McpMutationResult> SelectAsync(long account, ResearchSelection request, CancellationToken ct) =>
        commands.ExecuteAsync(account, request.RequestId, "select_research_candidate", request, async () =>
        {
            if (request.RequestId == Guid.Empty || request.CandidateId == Guid.Empty || request.Quantity is < 1 or > 10000)
                throw new UserImportException(400, "Choose a reviewed candidate, list and a package quantity between 1 and 10000.");
            if ((request.ExistingItemId is null) != (request.ExpectedUpdatedAt is null) ||
                request.ExistingItemId is <= 0 || request.ExpectedUpdatedAt is { Kind: not DateTimeKind.Utc })
                throw new UserImportException(400, "Supply an item ID and its UTC revision together.");
            await ProductService.LockCatalogueAsync(db, ct);
            await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id" = {account} FOR UPDATE""").SingleAsync(ct);
            await Account(account, ct);
            if (!await db.ShoppingLists.AnyAsync(l => l.Id == request.ListId && l.UserAccountId == account && !l.IsArchived
                && (l.ExpiresDate == null || l.ExpiresDate > clock.GetUtcNow().UtcDateTime), ct)) throw new UserImportException(404, "Choose an active shopping list.");
            var candidate = await db.ResearchCandidates.SingleOrDefaultAsync(c => c.Id == request.CandidateId && c.UserAccountId == account, ct)
                ?? throw new UserImportException(404, "Candidate was not found.");
            if (candidate.Validation != "AcceptedUnverified") throw new UserImportException(400, "Choose a candidate that passed validation.");
            var report = JsonSerializer.Deserialize<ResearchCandidateInput>(candidate.ReportJson, Json)!;
            if (validator.Validate(report).Length > 0) throw new UserImportException(400, "This candidate is no longer usable. Research it again.");
            var shop = await db.Shops.SingleOrDefaultAsync(s => s.Code == report.Retailer && s.IsActive, ct)
                ?? throw new UserImportException(409, "The reported retailer is no longer available.");
            if (report.ShopLocationId is { } branch && !await db.ShopLocations.AnyAsync(l => l.Id == branch && l.ShopId == shop.Id && l.IsActive, ct))
                throw new UserImportException(409, "The reported store is no longer available.");
            if (!await ShoppingPreferencesService.AllowsAsync(db, account, shop.Id, ct)) throw new UserImportException(409, "This retailer is no longer enabled.");
            var source = new ExtractedShopProduct { ShopCode = report.Retailer, ProductUrl = new(report.Url), Identity = report.Identity,
                ShopProductCode = ResearchEvidenceValidator.ProductCode(report.Retailer, new(report.Url)),
                SourceType = SourceType.AiResearch, CheckedDate = report.ObservedAt };
            var known = await mappings.FindPersonalAsync(account, shop.Id, source, ct);
            if (known.Count > 1) throw new UserImportException(409, "This retailer identity needs review before saving.");
            var resolved = await products.ResolvePersonalAsync(account, source, known.SingleOrDefault(), clock.GetUtcNow().UtcDateTime, ct, enrichExisting: false);
            if (resolved.Product is null) throw new UserImportException(409, "Product identity conflicts with a saved product. Research it again.");
            var normalisation = new ProductNormalisationService();
            if (source.Identity.Brand is { } brand && resolved.Product.Brand is { } savedBrand
                && normalisation.Text(brand) != normalisation.Text(savedBrand)
                || known.Count > 0 && matching.Match(source.Identity, ProductMatchingService.Identity(resolved.Product)).Type == MatchType.NoMatch
                    && normalisation.Text(source.Identity.Name) != normalisation.Text(resolved.Product.Name))
                throw new UserImportException(409, "The reported identity disagrees with your saved product. Review the source before choosing it.");
            await db.SaveChangesAsync(ct);
            // Never let unverified AI evidence overwrite an existing retailer observation/mapping.
            if (known.Count == 0)
            {
                var mapping = mappings.Save(shop, resolved.Product, null, source, 0);
                mapping.MatchType = MatchType.UserConfirmed;
                mapping.LastCheckedDate = null;
            }
            candidate.SelectedProductId = resolved.Product.Id;
            var job = await db.ResearchJobs.SingleAsync(j => j.Id == candidate.ResearchJobId && j.UserAccountId == account, ct);
            job.Status = "Selected";
            await db.SaveChangesAsync(ct);
            var repair = request.ExistingItemId.HasValue;
            if (repair && (report.Price is null || report.Match is "alternative" or "different_package"))
                throw new UserImportException(409, "Choose a priced match for this exact item.");
            var added = repair
                ? await library.RepairGenericAsync(account, request, resolved.Product, report.Identity.Name, job.Id, ct)
                : await library.AddOwnedAsync(account, resolved.Product.Id, request.ListId, request.Quantity, ct);
            var item = await db.ShoppingListProducts.SingleAsync(i => i.Id == added.ItemId, ct);
            if (item.ResearchGroupId is null)
            {
                var groupExists = await db.ShoppingListProducts.AnyAsync(i => i.ShoppingListId == request.ListId && i.ResearchGroupId == job.Id && i.Id != item.Id, ct);
                item.ResearchGroupId = job.Id;
                item.IsGroupChoice = !groupExists;
                if (item.IsGroupChoice) item.PreferredShopId = shop.Id;
                var now = new DateTime(clock.GetUtcNow().UtcTicks / 10 * 10, DateTimeKind.Utc);
                item.UpdatedDate = now > item.UpdatedDate ? now : item.UpdatedDate.AddTicks(10);
                await db.SaveChangesAsync(ct);
            }
            var reports = await ReadSelectedReportsAsync(db, account, [item.ProductId], ct);
            var linked = reports.GetValueOrDefault(item.ProductId)?.FirstOrDefault(r => r.CandidateId == candidate.Id);
            if (repair && linked?.ReportedPrice is null)
                throw new UserImportException(409, "This report is not the current saved price. Review the product again.");
            return new(1, repair ? "repaired" : added.AlreadyOnList ? "already_on_list" : "added", request.RequestId.ToString(), false,
                request.ListId.ToString(CultureInfo.InvariantCulture), added.ItemId.ToString(CultureInfo.InvariantCulture), item.UpdatedDate,
                ProductName: resolved.Product.Name, Quantity: item.Quantity,
                PriceOutcome: new(linked?.ReportedPrice is null ? "no_price_saved" : "ai_report_saved",
                    shop.Name, linked?.ReportedPrice, linked?.Currency, linked?.ReportedAt,
                    item.IsGroupChoice && item.PreferredShopId == shop.Id));
        }, ct);

    public Task<McpMutationResult> ResolveAsync(long account, Guid id, ResearchIssueUpdate request, CancellationToken ct) =>
        commands.ExecuteAsync(account, request.RequestId, "resolve_research_issue", new { id, request }, async () =>
        {
            await Account(account, ct);
            if (request.RequestId == Guid.Empty || request.Status is not ("Open" or "Resolved" or "CannotVerify")
                || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 1000)
                throw new UserImportException(400, "Choose an issue status and explain the action or remaining limitation.");
            var issue = await db.ResearchIssues.SingleOrDefaultAsync(i => i.Id == id && i.UserAccountId == account, ct)
                ?? throw new UserImportException(404, "Issue was not found.");
            if (issue.Revision != request.ExpectedRevision) throw new UserImportException(409, "This issue changed. Reload before updating.");
            // Acknowledgement closes workflow issues; it never upgrades evidence or modifies prices.
            issue.Status = request.Status; issue.Resolution = request.Reason; issue.Revision++;
            await db.SaveChangesAsync(ct);
            return new(1, "issue_updated", request.RequestId.ToString(), false);
        }, ct);

    private async Task<ShoppingList> LockRefreshListAsync(long account, long listId, bool automatic, CancellationToken ct)
    {
        await ProductService.LockCatalogueAsync(db, ct);
        var user = await db.UserAccounts.FromSqlInterpolated($"""SELECT * FROM "UserAccounts" WHERE "Id"={account} FOR UPDATE""").SingleAsync(ct);
        if (!user.IsActive || user.IsTrial || automatic && !user.AutoRefreshAiPrices)
            throw new UserImportException(403, "Price refresh is not authorized.");
        var list = await db.ShoppingLists.FromSqlInterpolated($"""SELECT * FROM "ShoppingLists" WHERE "Id"={listId} AND "UserAccountId"={account} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (list is null || list.IsArchived || list.ExpiresDate <= clock.GetUtcNow().UtcDateTime)
            throw new UserImportException(404, "Choose an active shopping list.");
        return list;
    }

    private IQueryable<ShopProduct> RefreshMappings(long account, long listId)
    {
        var allowed = ShoppingPreferencesService.AllowedShops(db, account).Select(s => s.Id);
        return db.ShopProducts.AsNoTracking().Include(m => m.Product).Include(m => m.Shop).Where(m => m.UserAccountId == account
            && m.Product.UserAccountId == account && m.IsActive && m.Shop.IsActive && !m.Product.IsDeleted && allowed.Contains(m.ShopId)
            && db.ShoppingListProducts.Any(i => i.ShoppingListId == listId && i.ProductId == m.ProductId && !i.IsHidden && !i.IsPurchased));
    }

    public Task<McpMutationResult> RefreshSavedPricesAsync(long account, SavedPriceBatch batch, CancellationToken ct)
    {
        if (batch is null || batch.RequestId == Guid.Empty || batch.ListId <= 0 || batch.Observations is not { Length: >= 1 and <= 20 }
            || batch.Observations.Any(o => o is null || o.MappingId <= 0)
            || batch.Observations.DistinctBy(o => (o.MappingId, o.LocationId)).Count() != batch.Observations.Length
            || JsonSerializer.SerializeToUtf8Bytes(batch, Json).Length > 60000)
            throw new ResearchValidationException("batch", "Supply a UUID requestId, listId and 1–20 unique mapping/location observations within 60000 bytes.");

        return commands.ExecuteAsync(account, batch.RequestId, "refresh_saved_prices", batch, async () =>
        {
            var list = await LockRefreshListAsync(account, batch.ListId, batch.Automatic, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var ids = batch.Observations.Select(o => o.MappingId).Distinct().ToArray();
            var rows = await RefreshMappings(account, list.Id).Where(m => ids.Contains(m.Id)).ToArrayAsync(ct);
            var latest = await RefreshObservationsAsync(account, rows, ct);
            var blocked = await BlockedMappingsAsync(account, rows, now, ct);
            var locationIds = batch.Observations.Where(o => o.LocationId != null).Select(o => o.LocationId!.Value).ToArray();
            var locations = await db.ShopLocations.Where(l => locationIds.Contains(l.Id) && l.IsActive).ToDictionaryAsync(l => l.Id, l => l.ShopId, ct);
            var job = new ResearchJob { Id = Guid.NewGuid(), UserAccountId = account, Query = "Saved price refresh",
                WorkflowVersion = ResearchWorkflow.Version, CreatedAt = now };
            var results = new List<SavedPriceResult>();
            var issues = new Dictionary<(string, string), ResearchIssue>();
            foreach (var o in batch.Observations)
            {
                var id = o.MappingId.ToString(CultureInfo.InvariantCulture);
                var location = o.LocationId?.ToString(CultureInfo.InvariantCulture);
                var m = rows.SingleOrDefault(m => m.Id == o.MappingId);
                if (m is null) { results.Add(new(id, location, "target_unavailable")); continue; }
                var observations = latest[m.Id];
                var previous = observations.FirstOrDefault(p => p.LocationId == o.LocationId);
                var status = ValidateRefresh(o, m, previous, observations.Length, blocked.Contains(m.Id),
                    o.LocationId is null || locations.GetValueOrDefault(o.LocationId.Value) == m.ShopId, now, out var report);
                if (status != null)
                {
                    results.Add(new(id, location, status, previous?.Price));
                    var target = MappingTarget(m.Id);
                    var detail = status is "retailer_inaccessible" or "price_unavailable" ? o.Evidence : status;
                    issues.TryAdd((target, status), new ResearchIssue { Id = Guid.NewGuid(), ResearchJobId = job.Id, UserAccountId = account,
                        Retailer = m.Shop.Code, Code = status, Target = target, Detail = detail });
                    continue;
                }

                db.ResearchCandidates.Add(new() { Id = Guid.NewGuid(), UserAccountId = account, ResearchJobId = job.Id,
                    Key = id + ":" + location, ReportJson = JsonSerializer.Serialize(report, Json),
                    Validation = "AcceptedUnverified", SelectedProductId = m.ProductId });
                results.Add(new(id, location, "price_refreshed", previous?.Price, o.Price,
                    previous?.Price is null ? null : previous.Price != o.Price, true));
            }
            var count = results.Count(r => r.ObservationUpdated);
            if (count > 0) list.UpdatedDate = new DateTime(Math.Max(now.Ticks / 10 * 10, list.UpdatedDate.Ticks + 10), DateTimeKind.Utc);
            job.Status = count == 0 ? "Failed" : count == results.Count ? "Completed" : "PartiallyCompleted";
            if (count > 0 || issues.Count > 0)
            {
                db.ResearchJobs.Add(job);
                db.ResearchIssues.AddRange(issues.Values);
            }
            return new(1, count == 0 ? "failed" : count == results.Count ? "completed" : "partial",
                batch.RequestId.ToString(), false, ListId: list.Id.ToString(CultureInfo.InvariantCulture),
                ResearchJobId: count > 0 || issues.Count > 0 ? job.Id.ToString() : null, Results: results.ToArray());
        }, ct);
    }

    private string? ValidateRefresh(SavedPriceObservation o, ShopProduct m, RefreshObservation? previous,
        int observationCount, bool blocked, bool validLocation, DateTime now, out ResearchCandidateInput? report)
    {
        report = null;
        if (!validLocation || previous is null && (observationCount > 0 || o.LocationId != null)) return "location_mismatch";
        if (previous?.ObservedAt != o.ExpectedObservedAt?.UtcDateTime) return "revision_conflict";
        if (blocked || previous is { Price: not null } && previous.DueAt > now) return "not_due";
        if (!validator.SameRetailerProduct(m.Shop.Code, m.ProductUrl, o.Url)) return "source_mismatch";
        if (o.Issue != null)
            return o.Issue is "retailer_inaccessible" or "price_unavailable" && o.Price is null && o.ObservedAt is null
                && !string.IsNullOrWhiteSpace(o.Evidence) && o.Evidence.Length <= 1000 ? o.Issue : "invalid_issue";
        if (o.ObservedAt is null || o.ObservedAt.Value.UtcDateTime <= previous?.ObservedAt
            || o.ObservedAt.Value.UtcDateTime < now.AddMinutes(-15)) return "fresh_observation_required";
        if (o.Price is null or <= 0) return "invalid_reported_price";
        if (o.LocationId != null && o.PriceScope != "StoreSpecific") return "location_mismatch";

        var identity = new ProductIdentity { Name = o.Name ?? "", Brand = o.Brand, Variant = o.Variant,
            GTIN = o.GTIN, PackQuantity = o.PackQuantity, PackSize = o.PackSize, PackUnit = o.PackUnit };
        report = new(o.MappingId.ToString(CultureInfo.InvariantCulture) + ":" + o.LocationId?.ToString(CultureInfo.InvariantCulture),
            m.Shop.Code, m.ProductUrl, identity, o.Evidence, o.ObservedAt.Value, o.Price, o.Currency,
            o.PriceScope, o.LocationId, o.Promotion, "exact", m.ProductId);
        if (validator.Validate(report).FirstOrDefault() is { } error) return error;
        if (JsonSerializer.Serialize(report, Json).Length > 12000) return "oversized_report";
        return matching.MatchesSavedPrice(ProductMatchingService.Identity(m.Product), identity) ? null : "identity_ambiguous";
    }

    private async Task<HashSet<long>> BlockedMappingsAsync(long account, ShopProduct[] rows, DateTime now, CancellationToken ct)
    {
        var retailers = rows.Select(m => m.Shop.Code).Distinct().ToArray();
        var targets = rows.Select(m => MappingTarget(m.Id)).ToArray();
        var cutoff = now.AddHours(-options.Value.RetryHours);
        var blocked = await db.ResearchIssues.Where(i => i.UserAccountId == account && retailers.Contains(i.Retailer)
            && i.Status == "Open" && i.Code == "retailer_inaccessible" && (i.Target == "" || targets.Contains(i.Target))
            && db.ResearchJobs.Any(j => j.Id == i.ResearchJobId && j.UserAccountId == account && j.CreatedAt > cutoff))
            .Select(i => new { i.Retailer, i.Target }).Distinct().ToListAsync(ct);
        return rows.Where(m => blocked.Any(i => i.Retailer == m.Shop.Code && (i.Target == "" || i.Target == MappingTarget(m.Id))))
            .Select(m => m.Id).ToHashSet();
    }

    public Task<McpMutationResult> ApplyPriceRefreshAsync(long account, ResearchPriceRefresh request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.CandidateId == Guid.Empty || request.ListId <= 0 || request.MappingId <= 0)
            throw new UserImportException(400, "Provide a refresh task, reviewed candidate and retry-safe request ID.");
        return commands.ExecuteAsync(account, request.RequestId, "apply_price_refresh", request, async () =>
        {
            var list = await LockRefreshListAsync(account, request.ListId, request.Automatic, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var mapping = await db.ShopProducts.Include(m => m.Product).Include(m => m.Shop).SingleOrDefaultAsync(m => m.Id == request.MappingId
                && m.UserAccountId == account && m.Product.UserAccountId == account && m.IsActive && m.Shop.IsActive && !m.Product.IsDeleted, ct);
            if (mapping is null || !await ShoppingPreferencesService.AllowsAsync(db, account, mapping.ShopId, ct)
                || !await db.ShoppingListProducts.AnyAsync(i => i.ShoppingListId == list.Id && i.ProductId == mapping.ProductId && !i.IsHidden && !i.IsPurchased, ct))
                throw new UserImportException(404, "The refresh target is no longer available on this list.");
            var candidate = await db.ResearchCandidates.SingleOrDefaultAsync(c => c.Id == request.CandidateId && c.UserAccountId == account
                && c.Validation == "AcceptedUnverified" && db.ResearchJobs.Any(j => j.Id == c.ResearchJobId && j.UserAccountId == account), ct)
                ?? throw new UserImportException(404, "Choose an accepted research candidate.");
            var report = JsonSerializer.Deserialize<ResearchCandidateInput>(candidate.ReportJson, Json)!;
            if (validator.Validate(report).Length != 0 || report.Price is null || report.RelatedProductId != mapping.ProductId
                || report.ShopLocationId != request.LocationId || report.Retailer != mapping.Shop.Code || report.Url != mapping.ProductUrl || report.Match != "exact"
                || matching.Match(ProductMatchingService.Identity(mapping.Product), report.Identity).Type != MatchType.Exact
                || candidate.SelectedProductId is { } selected && selected != mapping.ProductId)
                throw new UserImportException(400, "Refresh must describe the same exact product, package and source with an observed price.");
            if (report.ShopLocationId is { } location && !await db.ShopLocations.AnyAsync(l => l.Id == location && l.ShopId == mapping.ShopId && l.IsActive, ct))
                throw new UserImportException(400, "The observed location is unavailable.");
            var latest = await RefreshObservationsAsync(account, [mapping], ct);
            var previous = latest.GetValueOrDefault(mapping.Id, []).FirstOrDefault(o => o.LocationId == report.ShopLocationId);
            if ((latest.GetValueOrDefault(mapping.Id, []).Length > 0 && previous is null)
                || previous?.ObservedAt != request.ExpectedObservedAt?.UtcDateTime)
                throw new UserImportException(409, "The saved price changed. Read refresh tasks before trying again.");
            if (report.ObservedAt.UtcDateTime <= previous?.ObservedAt || report.ObservedAt.UtcDateTime < now.AddHours(-options.Value.ActivePriceHours))
                throw new UserImportException(400, "Supply a new, recent observation; old evidence cannot refresh a price.");
            candidate.SelectedProductId = mapping.ProductId;
            list.UpdatedDate = new DateTime(Math.Max(now.Ticks / 10 * 10, list.UpdatedDate.Ticks + 10), DateTimeKind.Utc);
            await db.SaveChangesAsync(ct);
            return new(1, "price_refreshed", request.RequestId.ToString(), false, ResearchJobId: candidate.ResearchJobId.ToString());
        }, ct);
    }

    private sealed record RefreshObservation(decimal? Price, DateTime? ObservedAt, DateTime? DueAt, string Currency, string Scope, long? LocationId);
    private async Task<Dictionary<long, RefreshObservation[]>> RefreshObservationsAsync(long account, ShopProduct[] mappings, CancellationToken ct)
    {
        var ids = mappings.Select(m => m.Id).ToArray();
        var prices = await db.ShopProductPrices.AsNoTracking().Where(p => ids.Contains(p.ShopProductId) && p.UserAccountId == account).ToArrayAsync(ct);
        var reports = await ReadSelectedReportsAsync(db, account, mappings.Select(m => m.ProductId).Distinct().ToArray(), ct);
        return mappings.ToDictionary(m => m.Id, m => {
            var observations = prices.Where(p => p.ShopProductId == m.Id).Select(p => {
                var due = p.CheckedDate.AddHours(options.Value.ActivePriceHours);
                if (p.SpecialEndDate is { } end && end < due) due = end;
                if (p.SpecialStartDate is { } start && start > p.CheckedDate && start < due) due = start;
                return new RefreshObservation(p.Price, p.CheckedDate, due, p.Currency, p.PriceScope.ToString(), p.ShopLocationId);
            }).Concat(reports.GetValueOrDefault(m.ProductId, []).Where(r => r.Retailer == m.Shop.Code && r.SourceUrl == m.ProductUrl)
                .Select(r => new RefreshObservation(r.ReportedPrice, r.ReportedAt.UtcDateTime, r.ReportedAt.UtcDateTime.AddHours(options.Value.ActivePriceHours),
                    r.Currency, r.PriceScope, long.TryParse(r.LocationId, out var id) ? id : null)));
            return observations.GroupBy(o => o.LocationId).Select(g => g.OrderByDescending(o => o.ObservedAt).First()).ToArray();
        });
    }

    private static string MappingTarget(long id) => "mapping:" + id.ToString(CultureInfo.InvariantCulture);

    public async Task<ResearchRefreshTask[]> RefreshTasksAsync(long account, long listId, int pageSize, CancellationToken ct)
    {
        await Account(account, ct);
        if (pageSize is < 1 or > 50) throw new UserImportException(400, "Choose between 1 and 50 tasks.");
        var now = clock.GetUtcNow().UtcDateTime;
        if (!await db.ShoppingLists.AnyAsync(l => l.Id == listId && l.UserAccountId == account && !l.IsArchived
            && (l.ExpiresDate == null || l.ExpiresDate > now), ct)) throw new UserImportException(404, "Choose an active shopping list.");
        var query = RefreshMappings(account, listId);
        var output = new List<ResearchRefreshTask>();
        // Read bounded pages instead of loading an unbounded catalogue. No claims or network work.
        long cursor = 0;
        while (output.Count < pageSize)
        {
            var rows = await query.Where(m => m.Id > cursor).OrderBy(m => m.Id).Take(100).ToArrayAsync(ct);
            if (rows.Length == 0) break;
            var blocked = await BlockedMappingsAsync(account, rows, now, ct);
            var latest = await RefreshObservationsAsync(account, rows, ct);
            foreach (var m in rows)
            {
                cursor = m.Id;
                if (blocked.Contains(m.Id)) continue;
                var observations = latest.GetValueOrDefault(m.Id, []);
                foreach (var p in observations.Length == 0 ? new RefreshObservation?[] { null } : observations)
                {
                    var due = p?.DueAt;
                    if (p?.Price is not null && p.ObservedAt <= now && due > now) continue;
                    var url = urls.Validate(m.ProductUrl);
                    if (!url.IsValid || ResearchEvidenceValidator.ProductCode(m.Shop.Code, url.ProductUrl!) is null) continue;
                    var safeUrl = new UriBuilder(url.ProductUrl!) { Query = "", Fragment = "" }.Uri.AbsoluteUri;
                    output.Add(new(m.Id.ToString(CultureInfo.InvariantCulture), m.ProductId.ToString(CultureInfo.InvariantCulture), m.Product.Name,
                        m.Shop.Code, safeUrl, p?.Price is null ? "missing_price" : "stale_or_promotional_price", p?.ObservedAt, due, p?.Price,
                        p?.Currency ?? "AUD", p?.Scope ?? "Unknown", p?.LocationId?.ToString(CultureInfo.InvariantCulture),
                        ResearchEvidenceValidator.ProductCode(m.Shop.Code, url.ProductUrl!), m.Product.Brand, m.Product.Variant,
                        m.Product.PackQuantity, m.Product.PackSize, m.Product.PackUnit));
                    if (output.Count == pageSize) return output.ToArray();
                }
            }
        }
        return output.ToArray();
    }
}
