using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers.Http;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Providers.Woolworths;

namespace myshoppinglist_api.Services;

// This policy reads facts in the independently fetched response, never AI claims.
public sealed class RetailerPriceVerificationPolicy
{
    public const string Version = "website-1";
    public static bool Eligible(ShopProductOffer offer) => offer.Currency == "AUD" && offer.Price >= 0
        && offer.PriceScope == PriceScope.Online && offer.Location is null && offer.InStock != false
        && offer.SpecialType is null && string.IsNullOrWhiteSpace(offer.SpecialDescription)
        && offer.SpecialStartDate is null && offer.SpecialEndDate is null;

    public async Task<ShopProductOffer> ApplyAsync(RetailerPage page, ExtractedShopProduct product,
        ShopProductOffer offer, CancellationToken ct)
    {
        var result = offer with { SourceType = SourceType.RetailerPage, PriceScope = PriceScope.Unknown, Location = null };
        // A single public Offer explicitly available by parcel delivery is an online
        // observation, not a national or branch price. No inference from page hosting.
        using var doc = await new HtmlParser().ParseDocumentAsync(page.Html, ct);
        var offers = new List<JsonElement>();
        try
        {
            foreach (var script in doc.QuerySelectorAll("script[type='application/ld+json']").Take(21))
            {
                using var json = JsonDocument.Parse(script.TextContent, new JsonDocumentOptions { MaxDepth = 32 });
                offers.AddRange(Products(json.RootElement).Where(p => MatchesProduct(p, page.Url, product))
                    .Select(p => Get(p, "offers").Clone()));
            }
        }
        catch (JsonException) { return result; }
        if (offers.Count != 1 || offers[0].ValueKind != JsonValueKind.Object) return result;
        var o = offers[0];
        var delivery = Text(o, "availableDeliveryMethod");
        if (Text(o, "@type") != "Offer" || !SameUrl(Text(o, "url"), page.Url)
            || delivery is not ("https://purl.org/goodrelations/v1#DeliveryModeParcelService" or "http://purl.org/goodrelations/v1#DeliveryModeParcelService")
            || Text(o, "priceCurrency") != "AUD"
            || !decimal.TryParse(Text(o, "price"), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount != offer.Price)
            return result;
        foreach (var field in new[] { "availableAtOrFrom", "eligibleRegion", "ineligibleRegion", "eligibleCustomerType",
            "eligibleQuantity", "eligibleTransactionVolume", "validFrom", "validThrough", "priceValidUntil" })
            if (Get(o, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return result;
        if (!OrdinaryUnitPrice(Get(o, "priceSpecification"))) return result;
        var visible = doc.Body?.TextContent ?? "";
        if (Regex.IsMatch(visible, @"member(?:s|ship)?\s+(?:only|price)|loyalty|\bmultibuy\b|\b(?:buy\s+\d|\d\s+for\s*\$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))) return result;
        return result with { PriceScope = PriceScope.Online };
    }

    private static bool MatchesProduct(JsonElement p, Uri url, ExtractedShopProduct product)
    {
        var productUrl = Text(p, "url"); var id = Text(p, "@id"); var sku = Text(p, "sku");
        // SKU-only binding is supported only for this retailer's validated product URL.
        var woolworthsCode = WoolworthsProductParser.ProductCode(url);
        return (SameUrl(productUrl, url) || SameUrl(id, url)
                || woolworthsCode is not null && product.ShopProductCode == woolworthsCode && sku == woolworthsCode)
            && (productUrl is null || SameUrl(productUrl, url)) && (id is null || SameUrl(id, url))
            && (sku is null || sku == product.ShopProductCode);
    }
    private static bool OrdinaryUnitPrice(JsonElement spec)
    {
        if (spec.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        // Unit information is not another purchasable offer. Reject other or conditional specifications.
        return spec.ValueKind == JsonValueKind.Object && Text(spec, "@type") == "UnitPriceSpecification"
            && Text(spec, "priceCurrency") == "AUD"
            && Text(spec, "priceType") is "https://schema.org/ListPrice" or "http://schema.org/ListPrice"
            && !string.IsNullOrWhiteSpace(Text(spec, "unitText"))
            && decimal.TryParse(Text(spec, "price"), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) && amount > 0
            && spec.EnumerateObject().All(p => p.Name is "@type" or "priceCurrency" or "priceType" or "unitText" or "price");
    }
    private static bool SameUrl(string? raw, Uri url)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var value) || value.Scheme != "https"
            || value.Query.Length != 0 || value.Fragment.Length != 0 || value.UserInfo.Length != 0 || value.Port != 443) return false;
        var code = WoolworthsProductParser.ProductCode(url);
        return code is not null ? WoolworthsProductParser.ProductCode(value) == code
            : value.Scheme == url.Scheme && value.IdnHost == url.IdnHost
                && value.AbsolutePath.TrimEnd('/') == url.AbsolutePath.TrimEnd('/');
    }
    private static JsonElement Get(JsonElement p, string k) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(k, out var v) ? v : default;
    private static string? Text(JsonElement p, string k) { var v = Get(p, k); return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null; }
    private static IEnumerable<JsonElement> Products(JsonElement p)
    {
        if (p.ValueKind == JsonValueKind.Array) foreach (var child in p.EnumerateArray()) foreach (var x in Products(child)) yield return x;
        if (p.ValueKind != JsonValueKind.Object) yield break;
        if (Text(p, "@type") == "Product") yield return p;
        if (Get(p, "@graph").ValueKind == JsonValueKind.Array) foreach (var x in Products(Get(p, "@graph"))) yield return x;
    }
}
