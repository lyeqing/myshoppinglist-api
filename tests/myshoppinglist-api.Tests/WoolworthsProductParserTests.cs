using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;
using myshoppinglist_api.Models;
using myshoppinglist_api.Providers.Http;
using myshoppinglist_api.Providers.Models;
using myshoppinglist_api.Providers.Woolworths;

namespace myshoppinglist_api.Tests;

public class WoolworthsProductParserTests
{
    internal static readonly Uri Url = new("https://www.woolworths.com.au/shop/productdetails/32731/coca-cola-classic-soft-drink-bottle");
    internal static readonly DateTimeOffset Checked = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);
    private static Task<ProviderResult<ExtractedShopProduct>> Parse(string html) => new WoolworthsProductParser().ParseAsync(new(Url, html, Checked), CancellationToken.None);
    private static ExtractedShopProduct Success(ProviderResult<ExtractedShopProduct> result) => Assert.IsType<ProviderResult<ExtractedShopProduct>.Success>(result).Value;
    private static string Change(Action<JsonObject, JsonObject> change, bool state = true)
    {
        using var doc = new HtmlParser().ParseDocument(WoolworthsFixture.Html);
        var ld = JsonNode.Parse(doc.QuerySelector("script[type='application/ld+json']")!.TextContent)!.AsObject();
        var next = JsonNode.Parse(doc.QuerySelector("script#__NEXT_DATA__")!.TextContent)!.AsObject();
        change(ld, next["props"]!["pageProps"]!["pdDetails"]!["Product"]!.AsObject());
        return $"<script type='application/ld+json'>{ld.ToJsonString()}</script>" + (state ? $"<script id='__NEXT_DATA__'>{next.ToJsonString()}</script>" : "");
    }
    [Fact]
    public async Task Observed_page_preserves_gtin_price_and_explicit_unit_measure()
    {
        var product = Success(await Parse(WoolworthsFixture.Html));
        Assert.Equal("32731", product.ShopProductCode); Assert.Equal("9300675001113", product.Identity.GTIN);
        Assert.Equal("Coca-Cola", product.Identity.Brand); Assert.Equal(1250, product.Identity.PackSize);
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(product.Offer).Value;
        Assert.Equal(2.25m, offer.Price); Assert.Equal(4.5m, offer.NormalPrice); Assert.Equal(1.8m, offer.UnitPrice);
        Assert.Equal("1L", offer.UnitPriceUnit); Assert.Equal(PriceScope.Unknown, offer.PriceScope); Assert.Null(offer.Location);
        Assert.Equal(Checked, offer.CheckedDate);
    }
    [Theory]
    [InlineData("Stockcode", "999")]
    [InlineData("Barcode", "9300675014779")]
    public async Task Conflicting_identity_is_rejected(string key, string value)
    {
        var result = await Parse(Change((_, p) => p[key] = value));
        Assert.Equal("product_identity_conflict", Assert.IsType<ProviderResult<ExtractedShopProduct>.Failure>(result).Error.Code);
    }
    [Theory]
    [InlineData("Price", "99")]
    [InlineData("Price", "-1")]
    [InlineData("Unit", "Kg")]
    public async Task Unreliable_prices_do_not_destroy_product_identity(string key, string value)
    {
        var product = Success(await Parse(Change((_, p) => p[key] = value)));
        Assert.IsType<ProviderResult<ShopProductOffer>.Failure>(product.Offer);
    }
    [Fact]
    public async Task Json_ld_only_does_not_mislabel_package_size_as_unit_price_measure()
    {
        var product = Success(await Parse(Change((_, _) => { }, false)));
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(product.Offer).Value;
        Assert.Null(offer.UnitPrice); Assert.Null(offer.UnitPriceUnit);
    }
    [Fact]
    public async Task Multipack_and_multibuy_remain_separate()
    {
        var product = Success(await Parse(Change((ld, p) => {
            ld["name"] = "Coca-Cola Classic Cans 375mL x 10 pack";
            p["DisplayName"] = "Coca-Cola Classic Cans 375mL x 10 pack"; p["PackageSize"] = "375mL x 10 pack";
            p["CentreTag"]!["TagContentText"] = "2 for $4";
        })));
        Assert.Equal(10, product.Identity.PackQuantity); Assert.Equal(375, product.Identity.PackSize);
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(product.Offer).Value;
        Assert.Equal(2.25m, offer.Price); Assert.Equal("2 for $4", offer.SpecialDescription);
    }
    [Theory]
    [InlineData("<title>Access Denied</title>", ProviderFailureKind.AccessRestricted)]
    [InlineData("<h2>We've looked everywhere for this page</h2>", ProviderFailureKind.NotFound)]
    [InlineData("<script type='application/ld+json'>{bad</script>", ProviderFailureKind.ParseError)]
    public async Task Missing_or_restricted_pages_are_honest_failures(string html, ProviderFailureKind kind) =>
        Assert.Equal(kind, Assert.IsType<ProviderResult<ExtractedShopProduct>.Failure>(await Parse(html)).Error.Kind);
    [Fact]
    public async Task Marketplace_is_not_reported_as_a_Woolworths_offer() =>
        Assert.Equal(ProviderFailureKind.NotSupported, Assert.IsType<ProviderResult<ExtractedShopProduct>.Failure>(
            await Parse(Change((_, p) => p["IsMarketProduct"] = true))).Error.Kind);
    [Fact]
    public async Task Another_seller_or_product_offer_is_not_used()
    {
        foreach (var key in new[] { "url", "seller" })
        {
            var product = Success(await Parse(Change((ld, _) => {
                if (key == "url") ld["offers"]![key] = "https://www.woolworths.com.au/shop/productdetails/999/other";
                else ld["offers"]![key] = new JsonObject { ["name"] = "Another seller" };
            })));
            Assert.IsType<ProviderResult<ShopProductOffer>.Failure>(product.Offer);
        }
    }
    [Theory]
    [InlineData("https://www.woolworths.com.au/shop/productdetails/32731", "32731")]
    [InlineData("https://www.woolworths.com.au/shop/productdetails/32731/name", "32731")]
    [InlineData("https://www.woolworths.com.au/shop/search/products", null)]
    [InlineData("https://evil.example/shop/productdetails/32731", null)]
    public void Product_urls_are_restricted(string url, string? expected) => Assert.Equal(expected, WoolworthsProductParser.ProductCode(new(url)));

    // Sanitized fields observed 5 December 2026. This is a parser fixture, not live price certification.
    internal static string WeetBixPage(Action<JsonObject, JsonObject>? change = null)
    {
        var ld = JsonNode.Parse("""
            {"@type":"Product","name":"Weet-Bix Breakfast Cereal 575g","brand":{"@type":"Organization","name":"Weet-Bix"},
            "sku":"793114","gtin":"19300652805045","offers":{"@type":"Offer","url":"https://www.woolworths.com.au/shop/productdetails/793114/weet-bix-breakfast-cereal",
            "price":5,"priceCurrency":"AUD","availability":"http://schema.org/InStock","seller":{"name":"Woolworths"},
            "priceSpecification":{"@type":"UnitPriceSpecification","priceCurrency":"AUD","priceType":"https://schema.org/ListPrice","price":0.87,"unitText":"575g"}}}
            """)!.AsObject();
        var state = JsonNode.Parse("""
            {"Stockcode":793114,"Barcode":"19300652805045","GtinFormat":14,"Brand":"Weet-Bix",
            "DisplayName":"Weet-Bix Breakfast Cereal 575g","PackageSize":"575g","Unit":"Each",
            "Price":5,"InstorePrice":5,"CupPrice":0.87,"CupMeasure":"100G","IsInStock":true,
            "IsOnSpecial":false,"IsEdrSpecial":false,"IsMarketProduct":false,"IsOnlineOnly":false}
            """)!.AsObject();
        change?.Invoke(ld, state);
        var next = new JsonObject { ["props"] = new JsonObject { ["pageProps"] = new JsonObject {
            ["pdDetails"] = new JsonObject { ["Product"] = state }, ["isRestrictedProduct"] = false } } };
        return $"<script type='application/ld+json'>{ld.ToJsonString()}</script><script id='__NEXT_DATA__' type='application/json'>{next.ToJsonString()}</script>";
    }

    [Fact]
    public async Task Current_page_shape_retains_observed_identity_and_unit_measure_without_inventing_scope_or_pack_count()
    {
        var product = Success(await new WoolworthsProductParser().ParseAsync(new(new("https://www.woolworths.com.au/shop/productdetails/793114"), WeetBixPage(), Checked), default));
        Assert.Equal("19300652805045", product.Identity.GTIN); Assert.Equal("Weet-Bix", product.Identity.Brand);
        Assert.Null(product.Identity.PackQuantity); Assert.Equal(575, product.Identity.PackSize);
        var offer = Assert.IsType<ProviderResult<ShopProductOffer>.Success>(product.Offer).Value;
        Assert.Equal(5, offer.Price); Assert.Equal(0.87m, offer.UnitPrice); Assert.Equal("100G", offer.UnitPriceUnit);
        Assert.Equal(PriceScope.Unknown, offer.PriceScope); Assert.Null(offer.Location);
    }

    [Theory]
    [InlineData("Stockcode", "999")]
    [InlineData("Barcode", "9300675014779")]
    [InlineData("Brand", "Another brand")]
    [InlineData("PackageSize", "375g")]
    public async Task Current_state_conflicts_are_not_hidden_by_json_ld(string key, string value)
    {
        var result = await new WoolworthsProductParser().ParseAsync(new(new("https://www.woolworths.com.au/shop/productdetails/793114"),
            WeetBixPage((_, state) => state[key] = value), Checked), default);
        Assert.Equal("product_identity_conflict", Assert.IsType<ProviderResult<ExtractedShopProduct>.Failure>(result).Error.Code);
    }

    [Fact]
    public async Task Malformed_or_duplicate_state_cannot_silently_drop_restrictions()
    {
        foreach (var extra in new[] { "<script id='__NEXT_DATA__'>{bad</script>", "<script id='__NEXT_DATA__'>{}</script><script id='__NEXT_DATA__'>{}</script>" })
            Assert.IsType<ProviderResult<ExtractedShopProduct>.Failure>(await Parse(Change((_, _) => { }, false) + extra));
    }
}
