using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Gergur.App;
using Gergur.Shopping;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// The price check (Shopping/, UI/PriceFlyout.cs, UI/MainForm.Prices.cs): reading a product off
/// a shop's page, asking Glitch Deals about it, and what the panel says. See "Price check" in
/// CLAUDE.md. Glitch Deals itself is never reached: a stand-in answers.
/// </summary>
public sealed class PriceCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gergur-tests", "prices-" + Guid.NewGuid().ToString("N"));

    public PriceCheckTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Token = "abcdef0123456789abcdef0123456789";

    private void Running(int port = 24110, string token = Token)
    {
        File.WriteAllText(Path.Combine(_dir, "port.txt"), port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
        File.WriteAllText(Path.Combine(_dir, "token.txt"), token + "\n");
    }

    // ------------------------------------------------------------------ reading the page

    /// <summary>Runs the read script under node against a page of these JSON-LD blocks and meta tags, and parses what it answered as Gergur does.</summary>
    private static ProductInfo? ReadPage(string[] jsonLd, Dictionary<string, string>? meta = null, string title = "")
    {
        var page = new StringBuilder();
        page.Append("const blocks = ").Append(JsonSerializer.Serialize(jsonLd)).Append(";\n");
        page.Append("const meta = ").Append(JsonSerializer.Serialize(meta ?? new Dictionary<string, string>())).Append(";\n");
        page.Append("const pageTitle = ").Append(JsonSerializer.Serialize(title)).Append(";\n");
        page.Append("""
            globalThis.document = { title: pageTitle,
              querySelectorAll: sel => sel === 'script[type="application/ld+json"]' ? blocks.map(t => ({ textContent: t })) : [],
              querySelector: sel => { const m = /property="([^"]+)"/.exec(sel); const k = m && m[1]; return k && k in meta ? { getAttribute: () => meta[k] } : null; } };
            const result =

            """);
        page.Append(ProductPage.ReadScript).Append(";\nprocess.stdout.write(JSON.stringify(result === undefined ? null : result));\n");
        return ProductPage.Parse(RunNode(page.ToString()));
    }

    [Fact]
    public void AProductIsReadFromItsJsonLd()
    {
        var product = ReadPage([
            """{"@context":"https://schema.org","@type":"BreadcrumbList"}""",
            """{"@context":"https://schema.org","@type":"Product","name":"Acme Phone 12 128GB","gtin13":"0123456789012","sku":"AP12-128","offers":{"@type":"Offer","price":"1,299.99","priceCurrency":"usd"}}""",
        ]);
        Assert.Equal(new ProductInfo("Acme Phone 12 128GB", 1299.99m, "USD", "0123456789012", "AP12-128"), product);
    }

    [Fact]
    public void AProductInAGraphWithSeveralOffersIsReadToo()
    {
        var product = ReadPage([
            """{"@graph":[{"@type":"WebPage"},{"@type":["Thing","Product"],"name":"Kettle","offers":[{"@type":"AggregateOffer","lowPrice":24.5,"priceCurrency":"EUR"}]}]}""",
        ]);
        Assert.Equal(new ProductInfo("Kettle", 24.5m, "EUR", null, null), product);
    }

    [Fact]
    public void WithoutJsonLdTheOpenGraphProductTagsAreRead()
    {
        var product = ReadPage(["{ not json"], new()
        {
            ["og:type"] = "product",
            ["og:title"] = "Desk Lamp",
            ["product:price:amount"] = "39.00",
            ["product:price:currency"] = "GBP",
        });
        Assert.Equal(new ProductInfo("Desk Lamp", 39.00m, "GBP", null, null), product);
    }

    /// <summary>
    /// Runs the read script under node against an Amazon-like page: no JSON-LD, elements by
    /// selector (text or an input's value) and the product detail rows.
    /// </summary>
    private static ProductInfo? ReadShopPage(string host, string path, Dictionary<string, (string? Text, string? Value)> elements, string[]? rows = null, Dictionary<string, string>? meta = null)
    {
        var page = new StringBuilder();
        page.Append("const host = ").Append(JsonSerializer.Serialize(host)).Append(";\n");
        page.Append("const path = ").Append(JsonSerializer.Serialize(path)).Append(";\n");
        page.Append("const els = ").Append(JsonSerializer.Serialize(elements.ToDictionary(e => e.Key, e => new { text = e.Value.Text, value = e.Value.Value }))).Append(";\n");
        page.Append("const rows = ").Append(JsonSerializer.Serialize(rows ?? [])).Append(";\n");
        page.Append("const meta = ").Append(JsonSerializer.Serialize(meta ?? new Dictionary<string, string>())).Append(";\n");
        page.Append("""
            globalThis.location = { hostname: host, pathname: path };
            globalThis.document = { title: "",
              querySelectorAll: sel => sel === "#detailBullets_feature_div li, #productDetails_techSpec_section_1 tr, #productDetails_detailBullets_sections1 tr" ? rows.map(t => ({ textContent: t })) : [],
              querySelector: sel => {
                const m = /property="([^"]+)"/.exec(sel);
                if (m) return m[1] in meta ? { getAttribute: () => meta[m[1]] } : null;
                const e = els[sel];
                if (e && e.text === "@THROW@") return { get textContent() { throw new Error("page world"); } };
                return e ? { textContent: e.text || "", value: e.value || "", getAttribute: () => e.value } : null;
              } };
            const result =

            """);
        page.Append(ProductPage.ReadScript).Append(";\nprocess.stdout.write(JSON.stringify(result === undefined ? null : result));\n");
        return ProductPage.Parse(RunNode(page.ToString()));
    }

    // The detail row as Amazon writes it, with direction marks around the colon.
    private static readonly string UpcRow = "UPC " + (char)0x200F + " : " + (char)0x200E + " 012044059272";

    [Fact]
    public void AnAmazonPageIsReadFromItsOwnElements()
    {
        // The shape of a real amazon.com product page (no JSON-LD, no og:type), its name made up.
        var product = ReadShopPage("www.amazon.com", "/dp/B08NYHVJ5N", new()
        {
            ["#productTitle"] = ("   Acme Deodorant, Sport Scent, 3.0 oz Pack of 3  ", null),
            ["input#twister-plus-price-data-price"] = (null, "10.99"),
            ["input#ASIN"] = (null, "B08NYHVJ5N"),
        }, ["Package Dimensions : 5 x 3 x 2 inches", UpcRow]);
        Assert.Equal(new ProductInfo("Acme Deodorant, Sport Scent, 3.0 oz Pack of 3", 10.99m, "USD", "012044059272", "B08NYHVJ5N"), product);
    }

    [Fact]
    public void AnAmazonPageWithoutThePriceInputTakesTheShownPriceAndTheAsinFromTheAddress()
    {
        var product = ReadShopPage("www.amazon.co.uk", "/Acme-Kettle/dp/B0ABCDEF12/ref=sr_1_1", new()
        {
            ["#productTitle"] = ("Acme Kettle", null),
            ["#corePrice_feature_div .a-price:not(.a-text-price) .a-offscreen"] = ("\u00a324.99", null),
        });
        Assert.Equal(new ProductInfo("Acme Kettle", 24.99m, "GBP", null, "B0ABCDEF12"), product);
    }

    [Fact]
    public void AnAmazonPriceThatIsNotAShortPriceIsNotTaken()
    {
        // A broad price element has held the page's style text.
        var product = ReadShopPage("www.amazon.com", "/dp/B0ABCDEF12", new()
        {
            ["#productTitle"] = ("Acme Lamp", null),
            ["#corePrice_feature_div .a-price:not(.a-text-price) .a-offscreen"] = (".a-price { color: #B12704; font-size: 1.2em; margin-left: 4px }", null),
        });
        Assert.Equal(new ProductInfo("Acme Lamp", null, "USD", null, "B0ABCDEF12"), product);
    }

    [Fact]
    public void ThePriceToPayComesBeforeTheOthers()
    {
        var product = ReadShopPage("www.amazon.com", "/dp/B0ABCDEF12", new()
        {
            ["#productTitle"] = ("Acme Lamp", null),
            ["#corePriceDisplay_desktop_feature_div .priceToPay .a-offscreen"] = ("$19.99", null),
            ["#corePrice_feature_div .a-price:not(.a-text-price) .a-offscreen"] = ("$24.99", null),
        });
        Assert.Equal(19.99m, product!.Price);
    }

    [Fact]
    public void APriceShownInAnotherCurrencyIsNotTakenForTheStores()
    {
        // amazon.com to a visitor in Canada: the price is not in dollars of the store's own.
        var abroad = ReadShopPage("www.amazon.com", "/dp/B0ABCDEF12", new()
        {
            ["#productTitle"] = ("Acme Lamp", null),
            ["#corePriceDisplay_desktop_feature_div .priceToPay .a-offscreen"] = ("CA$27.50", null),
        });
        Assert.Equal(27.50m, abroad!.Price);
        Assert.Null(abroad.Currency);
        // The store's own symbols are its currency.
        var home = ReadShopPage("www.amazon.de", "/dp/B0ABCDEF12", new()
        {
            ["#productTitle"] = ("Acme Lampe", null),
            ["#corePriceDisplay_desktop_feature_div .priceToPay .a-offscreen"] = ("27,50" + B_NBSP + B_EURO, null),
        });
        Assert.Equal(27.50m, home!.Price);
        Assert.Equal("EUR", home.Currency);
    }

    private static readonly string B_NBSP = ((char)0x00A0).ToString();
    private static readonly string B_EURO = ((char)0x20AC).ToString();

    [Theory]
    [InlineData("UPC : 012044059272 012044059289", null)]
    [InlineData("UPC : 012044059272 012044059272", "012044059272")]
    [InlineData("ISBN-13 : 978-0-13-468599-1", "9780134685991")]
    [InlineData("ISBN-10 : 0134685997", null)]
    [InlineData("Date First Available : 20240115", null)]
    public void OneBarcodeOrNone(string row, string? gtin)
    {
        var product = ReadShopPage("www.amazon.com", "/dp/B0ABCDEF12", new() { ["#productTitle"] = ("Acme Book", null) }, [row]);
        Assert.Equal(gtin, product!.Gtin);
    }

    [Fact]
    public void AnAmazonPageThatThrowsFallsThroughToItsOpenGraphTags()
    {
        // A page world whose title element throws: the Open Graph tags are still read.
        var meta = new Dictionary<string, string> { ["og:type"] = "product", ["og:title"] = "Acme Lamp", ["product:price:amount"] = "9.99" };
        var product = ReadShopPage("www.amazon.com", "/dp/B0ABCDEF12", new() { ["#productTitle"] = ("@THROW@", null) }, meta: meta);
        Assert.Equal(new ProductInfo("Acme Lamp", 9.99m, null, null, null), product);
    }

    [Fact]
    public void OnlyAmazonIsReadThatWay()
    {
        var elements = new Dictionary<string, (string? Text, string? Value)> { ["#productTitle"] = ("Acme Lamp", null) };
        // Another shop with an element of that name: not a product without its own markup.
        Assert.Null(ReadShopPage("amazon.example.com", "/dp/B0ABCDEF12", elements));
        Assert.Null(ReadShopPage("www.notamazon.com", "/dp/B0ABCDEF12", elements));
        // An Amazon page with no product title (a search, the home page) falls through.
        Assert.Null(ReadShopPage("www.amazon.com", "/s", new()));
    }

    [Fact]
    public void APageWithNoProductIsNotOne()
    {
        Assert.Null(ReadPage([], new() { ["og:type"] = "article", ["og:title"] = "News" }, "News"));
        Assert.Null(ReadPage(["""{"@type":"Product"}"""]));   // no name
        Assert.Null(ProductPage.Parse(null));
        Assert.Null(ProductPage.Parse("null"));
        Assert.Null(ProductPage.Parse("\"{ broken\""));
        Assert.Null(ProductPage.Parse("42"));
    }

    [Fact]
    public void WhatThePageSaysIsCutToCleanValues()
    {
        string json = JsonSerializer.Serialize(JsonSerializer.Serialize(new
        {
            name = "  Two\nlines\u200b and " + new string('x', 400),
            price = "-5",
            currency = "dollars",
            gtin = "12ab",
            sku = "\u0007",
        }));
        var product = ProductPage.Parse(json)!;
        Assert.StartsWith("Two lines and x", product.Name);
        Assert.Equal(ProductPage.MaxName, product.Name.Length);
        Assert.Null(product.Price);
        Assert.Null(product.Currency);
        Assert.Null(product.Gtin);
        Assert.Null(product.Sku);
    }

    [Theory]
    [InlineData("1299.99", "1299.99")]
    [InlineData("1,299.99", "1299.99")]
    [InlineData("1.299,99", "1299.99")]
    [InlineData("$12", "12")]
    [InlineData("1,299", "1299")]
    [InlineData("1299.995", null)]
    [InlineData("12.9995", "12.9995")]
    [InlineData("19.999", null)]
    [InlineData("1.299", null)]
    [InlineData("1,299.9999", null)]
    [InlineData("1.299.999", "1299999")]
    [InlineData("24.5", "24.5")]
    [InlineData("0", null)]
    [InlineData("free", null)]
    [InlineData("", null)]
    [InlineData("-5", null)]
    [InlineData("10-20", null)]
    public void APriceIsReadTheWayShopsWriteIt(string text, string? expected)
        => Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ProductPage.PriceOf(text));

    // ------------------------------------------------------------------ asking Glitch Deals

    [Fact]
    public void ItIsFoundOnlyByTheFilesItWritesWhileItRuns()
    {
        var deals = new GlitchDeals(_dir);
        Assert.Null(deals.Find());   // not running: no port file
        Running();
        Assert.Equal((24110, Token), deals.Find());
        Running(port: 80);
        Assert.Null(deals.Find());
        Running(token: "short");
        Assert.Null(deals.Find());
        Running(token: "has a space in it 0123456789");
        Assert.Null(deals.Find());
    }

    [Fact]
    public void OnlyATestInstanceLooksForItSomewhereElse()
    {
        Assert.Null(GlitchDeals.FolderFrom(null, @"C:\stand-in"));
        Assert.Null(GlitchDeals.FolderFrom(@"C:\test-data", null));
        Assert.Null(GlitchDeals.FolderFrom(@"C:\test-data", "relative"));
        Assert.Equal(@"C:\stand-in", GlitchDeals.FolderFrom(@"C:\test-data", @"C:\stand-in"));
    }

    private const string Answer = """
        {"status":"ok","product":{"name":"Acme Phone 12","matchedBy":"gtin","confidence":"high"},
         "current":{"store":"shop.example","price":1299.99,"currency":"USD"},
         "offers":[{"store":"Best Buy","price":1199.0,"currency":"USD","url":"https://bestbuy.example/p","condition":"new","inStock":true,"checkedAt":"2026-11-15T10:00:00Z"},
                   {"store":"Sketchy","price":"999","currency":"USD","url":"javascript:alert(1)","condition":"used","inStock":null,"checkedAt":"2026-11-15T10:00:00Z"}],
         "typical":{"price":1250,"count":6},
         "history":[{"at":"2026-11-01T00:00:00Z","price":1349.99,"store":"shop.example"},{"at":"2026-11-15T00:00:00Z","price":1299.99,"store":"shop.example"}],
         "lowest":{"price":1299.99,"at":"2026-11-15T00:00:00Z"},
         "verdict":{"label":"good","vsTypicalPct":-12.4,"comparable":true,"atLowestSeen":true,"cheaperAt":{"store":"Best Buy","price":1199,"url":"https://bestbuy.example/p","saves":100.99}},
         "comparedAt":"2026-11-15T10:00:00Z","notes":["Prices from Google Shopping."]}
        """;

    private sealed class StandIn(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(stop);
            Seen.Add((request, body));
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task ALookupGoesToTheServiceWithItsTokenAndWhatThePageSaid()
    {
        Running(port: 24110);
        var standIn = new StandIn((_, _) => Ok(Answer));
        using var deals = new GlitchDeals(_dir, standIn);
        var product = new ProductInfo("Acme Phone 12", 1299.99m, "USD", "0123456789012", null);

        var answer = await deals.LookupAsync("https://shop.example/p/12", product, "shop.example", compare: false);

        var (request, body) = Assert.Single(standIn.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:24110/lookup", request.RequestUri!.ToString());
        Assert.Equal(Token, Assert.Single(request.Headers.GetValues("X-GlitchDeals-Token")));
        Assert.False(request.Headers.Contains("Origin"));
        // Sent with its length, never chunked: the service is a plain Python server.
        Assert.NotNull(request.Content!.Headers.ContentLength);
        Assert.NotEqual(true, request.Headers.TransferEncodingChunked);
        using var sent = JsonDocument.Parse(body);
        Assert.Equal("https://shop.example/p/12", sent.RootElement.GetProperty("url").GetString());
        Assert.Equal("Acme Phone 12", sent.RootElement.GetProperty("title").GetString());
        Assert.Equal(1299.99m, sent.RootElement.GetProperty("price").GetDecimal());
        Assert.Equal("0123456789012", sent.RootElement.GetProperty("gtin").GetString());
        // A plain lookup never asks for a comparison: that is the click, which sends the name out.
        Assert.False(sent.RootElement.TryGetProperty("compare", out _));
        Assert.False(sent.RootElement.TryGetProperty("sku", out _));

        Assert.NotNull(answer);
        Assert.Equal("ok", answer!.Status);
        Assert.Equal(2, answer.Offers!.Count);
        Assert.Equal(999m, answer.Offers[1].Price);   // a number sent as a string still reads
        Assert.True(answer.WorthADot);

        await deals.LookupAsync("https://shop.example/p/12", product, "shop.example", compare: true);
        using var second = JsonDocument.Parse(standIn.Seen[1].Body);
        Assert.True(second.RootElement.GetProperty("compare").GetBoolean());
    }

    [Fact]
    public async Task NotRunningRefusedOrNonsenseIsNoAnswer()
    {
        var product = new ProductInfo("X", null, null, null, null);
        using (var none = new GlitchDeals(_dir, new StandIn((_, _) => Ok(Answer))))
            Assert.Null(await none.LookupAsync("https://a.example/", product, "a.example", false));
        Running();
        using (var refused = new GlitchDeals(_dir, new StandIn((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden))))
            Assert.Null(await refused.LookupAsync("https://a.example/", product, "a.example", false));
        using (var nonsense = new GlitchDeals(_dir, new StandIn((_, _) => Ok("""{"status":"maybe"}"""))))
            Assert.Null(await nonsense.LookupAsync("https://a.example/", product, "a.example", false));
        using (var broken = new GlitchDeals(_dir, new StandIn((_, _) => Ok("<html>"))))
            Assert.Null(await broken.LookupAsync("https://a.example/", product, "a.example", false));
        using (var down = new GlitchDeals(_dir, new StandIn((_, _) => throw new HttpRequestException("refused"))))
            Assert.Null(await down.LookupAsync("https://a.example/", product, "a.example", false));
    }

    [Fact]
    public void TheFullSearchCarriesItsTokenInTheFragmentAndTheHistoryNeverKeepsIt()
    {
        Running(port: 24110);
        using var deals = new GlitchDeals(_dir);
        string url = deals.FullSearchUrl("Acme Phone 12 & case", run: true)!;
        Assert.Equal($"http://127.0.0.1:24110/app?q=Acme%20Phone%2012%20%26%20case&run=1#token={Token}", url);
        Assert.Equal("http://127.0.0.1:24110/app?q=Acme%20Phone%2012%20%26%20case&run=1", GlitchDeals.WithoutToken(url));
        Assert.Equal("https://shop.example/p#token=abc", GlitchDeals.WithoutToken("https://shop.example/p#token=abc"));
        Assert.Null(new GlitchDeals(Path.Combine(_dir, "nowhere")).FullSearchUrl("x", run: true));
        // After other fragment text too, and on any loopback name.
        Assert.Equal("http://127.0.0.1:24110/app#x=1", GlitchDeals.WithoutToken("http://127.0.0.1:24110/app#x=1&token=abc"));
        Assert.Equal("http://localhost:24110/app", GlitchDeals.WithoutToken("http://localhost:24110/app#TOKEN=abc"));
        // A query that says token is not the fragment, and stays.
        Assert.Equal("http://127.0.0.1:24110/app?token=abc", GlitchDeals.WithoutToken("http://127.0.0.1:24110/app?token=abc"));
        // Only a value named exactly token: a local app's own sign-in values are left alone,
        // and the rest of the fragment kept.
        Assert.Equal("http://localhost:3000/cb#access_token=x", GlitchDeals.WithoutToken("http://localhost:3000/cb#access_token=x"));
        Assert.Equal("http://localhost:3000/cb#id_token=x&csrf_token=y", GlitchDeals.WithoutToken("http://localhost:3000/cb#id_token=x&csrf_token=y"));
        Assert.Equal("http://127.0.0.1:24110/app#view=2", GlitchDeals.WithoutToken("http://127.0.0.1:24110/app#token=abc&view=2"));
    }

    [Fact]
    public void ATabOnTheFullSearchPageNeverHoldsTheToken()
    {
        // Through the tab itself: its address is what the session, reopen and /tabs keep.
        Running(port: 24110);
        using var deals = new GlitchDeals(_dir);
        string url = deals.FullSearchUrl("Acme Phone", run: true)!;
        var tab = new Gergur.Tabs.Tab(null!, new Gergur.Tabs.TabSnapshot(url, "Glitch Deals", ""));
        Assert.Equal("http://127.0.0.1:24110/app?q=Acme%20Phone&run=1", tab.Url);
        Assert.DoesNotContain(Token, tab.Url);
        Assert.DoesNotContain(Token, tab.CommittedSourceForOtherThreads);
        var shop = new Gergur.Tabs.Tab(null!, new Gergur.Tabs.TabSnapshot("https://shop.example/p#token=abc", "Shop", ""));
        Assert.Equal("https://shop.example/p#token=abc", shop.Url);
    }

    private static readonly ProductInfo Phone = new("Acme Phone", 199, "USD", null, "A-1");
    private static readonly ProductInfo Case = new("Acme Case", 19, "USD", null, "C-1");

    [Fact]
    public void ANewProductIsTakenAtOnce()
    {
        Assert.Equal((Phone, false), MainForm.Settle(Phone, before: null, samePath: false, attempt: 0));
        Assert.Equal((Case, false), MainForm.Settle(Case, before: Phone, samePath: false, attempt: 0));
    }

    [Fact]
    public void APageWithNoProductYetIsReadAgainThenLeft()
    {
        for (int attempt = 0; attempt < MainForm.ReadRetries; attempt++)
            Assert.Equal((null, true), MainForm.Settle(null, before: null, samePath: false, attempt));
        Assert.Equal((null, false), MainForm.Settle(null, before: null, samePath: false, MainForm.ReadRetries));
    }

    [Fact]
    public void TheProductBeforeAtAnotherPathIsNeverTakenForThisPage()
    {
        // A shop changing pages in place, its document still on the product before.
        Assert.Equal((null, true), MainForm.Settle(Phone, before: Phone, samePath: false, attempt: 0));
        Assert.Equal((null, false), MainForm.Settle(Phone, before: Phone, samePath: false, MainForm.ReadRetries));
        // Once the page shows its own, that is taken.
        Assert.Equal((Case, false), MainForm.Settle(Case, before: Phone, samePath: false, attempt: 1));
    }

    [Fact]
    public void TheSameProductAtTheSamePathIsKeptOnceTheReadsRunOut()
    {
        // ?ref= or ?color= changed on the same product: it is still that product.
        Assert.Equal((null, true), MainForm.Settle(Phone, before: Phone, samePath: true, attempt: 0));
        Assert.Equal((Phone, false), MainForm.Settle(Phone, before: Phone, samePath: true, MainForm.ReadRetries));
    }

    [Fact]
    public void AnAnchorIsTheSamePageAndAParameterTheSamePath()
    {
        Assert.True(MainForm.SamePage("https://shop.example/p?sku=1", "https://shop.example/p?sku=1#reviews"));
        Assert.False(MainForm.SamePage("https://shop.example/p?sku=1", "https://shop.example/p?sku=2"));
        Assert.True(MainForm.SamePath("https://shop.example/p?ref=a", "https://SHOP.example/p?ref=b"));
        Assert.False(MainForm.SamePath("https://shop.example/p/1", "https://shop.example/p/2"));
        Assert.False(MainForm.SamePath(null, "https://shop.example/p/2"));
    }

    [Fact]
    public void OffersKeepOnlyLinksThatMayBeOpenedAndCurrenciesThatAreCodes()
    {
        string json = "{\"status\":\"ok\",\"current\":{\"currency\":\"usd and more text\"},\"offers\":["
            + "{\"store\":\"A\",\"currency\":\"eur\",\"url\":\"https://a.example/p\"},"
            + "{\"store\":\"B\",\"currency\":\"USD\",\"url\":\"javascript:alert(1)\"},"
            + "{\"store\":\"C\",\"url\":\"https://c.example/" + new string('x', 3000) + "\"}]}";
        var answer = GlitchDeals.Parse(json)!;
        Assert.Null(answer.Current!.Currency);
        Assert.Equal("EUR", answer.Offers![0].Currency);
        Assert.Equal("https://a.example/p", answer.Offers[0].Url);
        Assert.Null(answer.Offers[1].Url);
        Assert.Null(answer.Offers[2].Url);
    }

    [Fact]
    public async Task WhetherItIsRunningIsKnownForAWhileThenLookedAtAgain()
    {
        using var deals = new GlitchDeals(_dir, listening: _ => true);
        Assert.False(deals.Running);
        Running(port: 24110);
        // Still the answer of a moment ago: the files are not read on every ask.
        Assert.False(deals.Running);
        await Task.Delay(GlitchDeals.RunningKnownFor + TimeSpan.FromMilliseconds(300));
        Assert.True(deals.Running);
    }

    [Fact]
    public void FilesLeftByACrashWithNothingListeningAreNotRunning()
    {
        // Its port file outlives a crash or a reboot: the panel then said nothing of Start.
        Running(port: 24110);
        int asked = 0;
        using var down = new GlitchDeals(_dir, listening: port => { asked = port; return false; });
        Assert.False(down.Running);
        Assert.Equal(24110, asked);
        using var up = new GlitchDeals(_dir, listening: _ => true);
        Assert.True(up.Running);
    }

    [Fact]
    public void AListenerIsSeenOnlyWhileItListens()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.True(GlitchDeals.ListeningOnLoopback(port));
        listener.Stop();
        Assert.False(GlitchDeals.ListeningOnLoopback(port));
    }

    [Fact]
    public void ThePageIsToldWithoutItsFragmentAndNoLongerThanTheCap()
    {
        Assert.Equal("https://shop.example/p?sku=1", GlitchDeals.ForService("https://shop.example/p?sku=1#reviews"));
        Assert.Equal("https://shop.example/p", GlitchDeals.ForService("https://shop.example/p"));
        string longOne = "https://shop.example/p?q=" + new string('a', 5000);
        Assert.Equal(GlitchDeals.MaxUrl, GlitchDeals.ForService(longOne).Length);
    }

    [Fact]
    public async Task TheLookupSendsThePageWithoutItsFragment()
    {
        Running(port: 24110);
        string? sent = null;
        var handler = new StandIn((_, body) =>
        {
            sent = body;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"unknown\"}") };
        });
        using var deals = new GlitchDeals(_dir, handler);
        _ = await deals.LookupAsync("https://shop.example/p?sku=1#signin=me@example.com", new ProductInfo("Acme", 5, "USD", null, null), "shop.example", compare: false);
        using var body = JsonDocument.Parse(sent!);
        Assert.Equal("https://shop.example/p?sku=1", body.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public void ARealAnswerAfterACompareIsReadWhole()
    {
        // The shape Glitch Deals answered for a real product page after a compare, its store
        // links shortened: marketplace store names kept as given, offers with no stock known.
        const string real = """
            {"status": "ok", "product": {"name": "Corsair Vengeance DDR5 32GB", "matchedBy": "title", "confidence": "high"},
             "current": {"store": "Best Buy", "price": 499.99, "currency": "USD"},
             "offers": [
              {"store": "Newegg.com", "price": 499.99, "currency": "USD", "url": "https://www.google.com/search?ibp=oshop&q=x", "condition": "new", "inStock": null, "checkedAt": "2026-11-15T17:06:29Z"},
              {"store": "DoorDash - Best Buy US", "price": 499.99, "currency": "USD", "url": "https://www.google.com/goto?url=CAES", "condition": "new", "inStock": null, "checkedAt": "2026-11-15T17:06:29Z"},
              {"store": "Walmart - Newegg Inc.", "price": 499.99, "currency": "USD", "url": "https://www.google.com/goto?url=CAES", "condition": "new", "inStock": null, "checkedAt": "2026-11-15T17:06:29Z"},
              {"store": "Grooves-Inc.com", "price": 901.41, "currency": "USD", "url": "https://www.google.com/goto?url=CAES", "condition": "new", "inStock": null, "checkedAt": "2026-11-15T17:06:29Z"}],
             "typical": {"price": 499.99, "count": 6},
             "history": [{"at": "2026-11-15T17:05:56Z", "price": 499.99, "store": "Best Buy"}],
             "lowest": {"price": 499.99, "at": "2026-11-15T17:05:56Z"},
             "verdict": {"label": "typical", "vsTypicalPct": 0.0, "comparable": true, "atLowestSeen": true, "cheaperAt": null},
             "comparedAt": "2026-11-15T17:06:29Z", "notes": []}
            """;
        var answer = GlitchDeals.Parse(real)!;
        Assert.Equal("Corsair Vengeance DDR5 32GB", answer.Product!.Name);
        Assert.Equal(4, answer.Offers!.Count);
        Assert.Equal("Walmart - Newegg Inc.", answer.Offers[2].Store);
        Assert.Null(answer.Offers[1].InStock);
        Assert.Equal(901.41m, answer.Offers[3].Price);
        Assert.Equal("typical", answer.Verdict!.Label);
        Assert.False(answer.Pending);
        // Lowest seen, but on one price only: no dot for that.
        Assert.False(answer.WorthADot);
        Assert.All(answer.Offers, o => Assert.True(PriceFlyout.Openable(o.Url)));
        Assert.Empty(answer.Notes!);
    }

    [Fact]
    public void WhatTheServiceSaysIsOnePrintableLineBeforeItIsShown()
    {
        string dirty = "{\"status\":\"ok\",\"product\":{\"name\":\"Acme" + "\\u202e" + "\\n" + new string('x', 400) + "\"},"
            + "\"offers\":[{\"store\":\"Shop" + "\\u0007" + "\",\"condition\":\"new" + "\\r\\n" + "\"}],"
            + "\"verdict\":{\"comparable\":true,\"atLowestSeen\":false,\"cheaperAt\":{\"store\":\"Other" + "\\u200b" + "\"}},"
            + "\"notes\":[\"a" + "\\t" + "b\"]}";
        var answer = GlitchDeals.Parse(dirty)!;
        Assert.StartsWith("Acme x", answer.Product!.Name);
        Assert.Equal(GlitchDeals.MaxShown, answer.Product.Name!.Length);
        Assert.Equal("Shop", answer.Offers![0].Store);
        Assert.Equal("new", answer.Offers[0].Condition);
        Assert.Equal("Other", answer.Verdict!.CheaperAt!.Store);
        Assert.Equal("a b", answer.Notes![0]);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("claude", false, false)]
    [InlineData(null, true, false)]
    public void TabsAnAgentOpenedOrScriptedAreNotRead(string? agentName, bool scripted, bool read)
        => Assert.Equal(read, MainForm.PersonsPage(agentName, scripted));

    [Fact]
    public void TheStateMachineOnlyShowsAndComparesForThePageInFront()
    {
        // No seam for a Tab here: pinned in the source, and run live (see CLAUDE.md).
        string prices = Source(Path.Combine("UI", "MainForm.Prices.cs"));
        Assert.Contains("if (Current(state))\n                ShowPrice(state);", prices.Replace("\r\n", "\n"));
        Assert.Contains("_prices.TryGetValue(tab, out var state) && Current(state))", prices);
        Assert.Contains("&& SamePage(state.Tab.Url, state.Url) && Readable(state.Tab);", prices);
        Assert.Contains("private static bool Readable(Tab tab) => IsShopAddress(tab.Url) && PersonsPage(tab.AgentName, tab.AgentScriptedThisDocument);", prices);
    }

    private static string Source(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Gergur.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Gergur.slnx not found"), "src", "Gergur", relative));
    }

    // ------------------------------------------------------------------ the panel

    [Fact]
    public void PricesAndTheVerdictAreSaidPlainly()
    {
        var answer = GlitchDeals.Parse(Answer)!;
        Assert.Equal("$1,299.99", PriceText.Money(1299.99m, "USD"));
        Assert.Equal("24.50 EUR", PriceText.Money(24.5m, "EUR"));
        Assert.Equal("Good price, 12% under typical", PriceText.Verdict(answer.Verdict));
        Assert.Equal("$1,299.99 at shop.example", PriceText.PriceLine(answer));
        Assert.Equal("Good price, 12% under typical, lowest seen", PriceText.VerdictLine(answer));
        // Not comparable (another currency, a doubtful match): no label at all.
        Assert.Equal("", PriceText.Verdict(answer.Verdict! with { Comparable = false }));
        Assert.False((answer with { Verdict = answer.Verdict! with { Comparable = false, AtLowestSeen = false } }).WorthADot);
    }

    [Fact]
    public void OnlyPricedOffersAreListedAndOnlyWebPagesOpened()
    {
        var answer = GlitchDeals.Parse(Answer)!;
        var many = answer with { Offers = Enumerable.Range(1, 9).Select(i => new PriceOffer("S" + i, i, "USD", "https://s.example/" + i, "new", true, null)).Append(new PriceOffer("Unpriced", null, "USD", null, null, null, null)).ToList() };
        Assert.Equal(PriceFlyout.MaxOffers, PriceFlyout.OffersToList(many).Count);
        Assert.DoesNotContain(PriceFlyout.OffersToList(many), o => o.Store == "Unpriced");
        Assert.True(PriceFlyout.Openable("https://bestbuy.example/p"));
        Assert.False(PriceFlyout.Openable("javascript:alert(1)"));
        Assert.False(PriceFlyout.Openable("file:///C:/Windows/notepad.exe"));
        Assert.False(PriceFlyout.Openable(null));
    }

    [Fact]
    public void TheHistoryLineRunsOldestToNewestCheapestAtTheBottom()
    {
        var area = new Rectangle(10, 20, 101, 41);
        var points = PriceFlyout.HistoryPoints([new PriceSeen(null, 10, null), new PriceSeen(null, null, null), new PriceSeen(null, 20, null), new PriceSeen(null, 15, null)], area);
        Assert.Equal(3, points.Count);
        Assert.Equal(new PointF(10, 60), points[0]);    // cheapest, at the bottom, left
        Assert.Equal(new PointF(60, 20), points[1]);    // dearest, at the top
        Assert.Equal(110, points[2].X);
        var flat = PriceFlyout.HistoryPoints([new PriceSeen(null, 5, null), new PriceSeen(null, 5, null)], area);
        Assert.All(flat, p => Assert.Equal(40.5f, p.Y));
        Assert.Empty(PriceFlyout.HistoryPoints([new PriceSeen(null, 5, null)], area));
    }

    [Theory]
    [InlineData("https://shop.example/p/1", true)]
    [InlineData("http://shop.example/p/1", false)]
    [InlineData("https://127.0.0.1:24110/app", false)]
    [InlineData("file:///C:/x.html", false)]
    [InlineData("about:blank", false)]
    [InlineData("https://192.168.1.1/admin", false)]
    [InlineData("https://[fe80::1]/", false)]
    [InlineData("https://router/", false)]
    [InlineData("https://nas.local/p", false)]
    [InlineData("https://printer.home.arpa/", false)]
    [InlineData("https://shop.localhost/p", true)]
    [InlineData("https://www.bestbuy.com/site/p", true)]
    public void OnlyWebShopsAreRead(string url, bool read) => Assert.Equal(read, MainForm.IsShopAddress(url));

    // ------------------------------------------------------------------ the setting and the button

    [Fact]
    public void TheSettingIsOffUntilThePersonTurnsItOnAndAgentsCannot()
    {
        Assert.False(new Settings().PriceCheck);
        var settings = new Settings();
        string? refused = SettingsPatch.Apply(settings, JsonDocument.Parse("""{"PriceCheck": true}""").RootElement, [], [], []);
        Assert.Contains("PriceCheck", refused);
        Assert.False(settings.PriceCheck);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheTagIsOnTheToolbarOnlyWhileOnAndInThePersonsWindows(bool on, bool agentsWindow)
    {
        OnSta(() =>
        {
            using var form = MainForm.ForLayoutTest(new Settings { PriceCheck = on }, agentsWindow);
            bool shown = form.ToolbarButtons.Any(b => b.AccessibleName == "Price check");
            Assert.Equal(on && !agentsWindow, shown);
            Assert.Equal(on && !agentsWindow, MainForm.PriceButtonShown(on, agentsWindow));
            var buttons = form.ToolbarButtons;
            for (int i = 1; i < buttons.Length; i++)
                Assert.True(buttons[i].Right <= buttons[i - 1].Left, $"button {i} at {buttons[i].Bounds} runs into {buttons[i - 1].Bounds}");
        });
    }

    private static void OnSta(Action work)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { work(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            throw error;
    }

    private static string RunNode(string javascript)
    {
        string path = Path.Combine(Path.GetTempPath(), $"gergur-price-{Guid.NewGuid():n}.js");
        File.WriteAllText(path, javascript);
        try
        {
            Process? node;
            try
            {
                node = Process.Start(new ProcessStartInfo("node", $"\"{path}\"")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Fail("node is needed to run the page scripts under test and was not found on PATH (checks.sh needs it too)");
                throw;
            }
            using (node)
            {
                Assert.NotNull(node);
                var printed = node.StandardOutput.ReadToEndAsync();
                var complaint = node.StandardError.ReadToEndAsync();
                Assert.True(node.WaitForExit(30_000), "node did not finish");
                Assert.True(Task.WaitAll([printed, complaint], 5_000), "node did not close its pipes");
                Assert.True(node.ExitCode == 0, complaint.Result);
                return printed.Result;
            }
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    // ------------------------------------------------------------------ starting Glitch Deals

    [Fact]
    public void WhileItIsDownThePanelOffersToStartItAnywhere()
    {
        // No product on the page, and none read yet: still offered, so it can be started from anywhere.
        var view = MainForm.ViewOf(null, () => false, canStart: () => true, starting: false, startFailed: false);
        Assert.True(view.ServiceDown);
        Assert.True(view.CanStart);
        Assert.Equal("Glitch Deals is not running", view.Headline);
        Assert.Equal("Press Start Glitch Deals below.", view.Detail);

        Assert.Equal("Run python -m glitchdeals start once in the Glitched Deels folder.",
            MainForm.ViewOf(null, () => false, canStart: () => false, starting: false, startFailed: false).Detail);
        var starting = MainForm.ViewOf(null, () => false, canStart: () => true, starting: true, startFailed: false);
        Assert.True(starting.Starting);
        Assert.Equal("Starting it...", starting.Detail);
        Assert.Contains("did not start", MainForm.ViewOf(null, () => false, canStart: () => true, starting: false, startFailed: true).Detail);

        // Running, with nothing on the page: as before.
        var up = MainForm.ViewOf(null, () => true, canStart: () => true, starting: false, startFailed: false);
        Assert.False(up.ServiceDown);
        Assert.Same(PriceView.NotAProduct, up);
    }

    [Fact]
    public void TheStatusLineSaysWhatItIsDoing()
    {
        var status = GlitchDeals.ParseStatus("""
            {"ok": true, "googleShopping": true, "usage": {"used": 12, "budget": 250},
             "background": {"running": true, "tasks": {"hunts": {"every": 15}}, "recentAlerts": []}}
            """);
        Assert.Equal(new DealsStatus(true, 12, 250), status);
        Assert.Equal("Running in the background. 12 of 250 searches used", PriceText.StatusLine(status));
        Assert.Equal("Running", PriceText.StatusLine(new DealsStatus(false, null, null)));
        Assert.Equal("Running in the background", PriceText.StatusLine(new DealsStatus(true, 3, 0)));
        Assert.Null(PriceText.StatusLine(null));
        Assert.Null(GlitchDeals.ParseStatus("not json"));
        Assert.Null(GlitchDeals.ParseStatus("[1]"));
        Assert.Equal(new DealsStatus(null, null, null), GlitchDeals.ParseStatus("""{"usage": {"used": "12", "budget": -1}, "background": 5}"""));
    }

    [Fact]
    public async Task StartingSomethingAlreadyUpRunsNothing()
    {
        Running();
        // No starter in the folder: had it been needed, nothing could have run.
        using var deals = new GlitchDeals(_dir, new StandIn((r, _) => r.RequestUri!.AbsolutePath == "/health" ? Ok("{}") : new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.True(await deals.StartAsync());
        Assert.False(deals.CanStart);
    }

    [Fact]
    public async Task WithNoStarterAStartIsRefusedAtOnce()
    {
        using var deals = new GlitchDeals(_dir, new StandIn((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        Assert.False(deals.CanStart);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await deals.StartAsync());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TheStarterIsRunAndItIsWaitedForUntilItAnswers()
    {
        // A stand-in starter in Glitch Deals' place: run through Windows Script Host as the real
        // one is, it writes the port and token files, and the service answers /health once they are there.
        string marker = Path.Combine(_dir, "started.txt");
        File.WriteAllText(Path.Combine(_dir, "start.vbs"),
            "Set fs = CreateObject(\"Scripting.FileSystemObject\")\r\n"
            + $"fs.CreateTextFile(\"{Path.Combine(_dir, "port.txt")}\").Write \"24110\"\r\n"
            + $"fs.CreateTextFile(\"{Path.Combine(_dir, "token.txt")}\").Write \"{Token}\"\r\n"
            + $"fs.CreateTextFile(\"{marker}\").Write \"x\"\r\n");
        using var deals = new GlitchDeals(_dir, new StandIn((r, _) =>
            r.RequestUri!.AbsolutePath == "/health" && r.Headers.TryGetValues("X-GlitchDeals-Token", out var t) && t.Single() == Token
                ? Ok("{}")
                : new HttpResponseMessage(HttpStatusCode.NotFound)), listening: _ => true);
        Assert.True(deals.CanStart);
        Assert.True(await deals.StartAsync());
        Assert.True(File.Exists(marker));
        Assert.True(deals.Running);
    }

    [Fact]
    public async Task AStarterThatBringsNothingUpIsSaidNotToHaveWorked()
    {
        // Runs, does nothing: the service never answers, and the wait gives up.
        File.WriteAllText(Path.Combine(_dir, "start.vbs"), "' does nothing\r\n");
        using var deals = new GlitchDeals(_dir, new StandIn((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var watch = Stopwatch.StartNew();
        Assert.False(await deals.StartAsync(wait: TimeSpan.FromSeconds(1.5)));
        Assert.InRange(watch.Elapsed.TotalSeconds, 1, 10);
        // Asked to stop: no, at once, never an exception.
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.False(await deals.StartAsync(stop.Token));
    }

    [Fact]
    public void AnAnswerAlreadyHadStaysWhenItGoesDownWithStartInPlaceOfCompare()
    {
        var state = new MainForm.PriceState(null!, "https://shop.example/p")
        {
            Read = true,
            Product = new ProductInfo("Acme Phone 12", 1299.99m, "USD", null, null),
            Answer = GlitchDeals.Parse(Answer),
        };
        var up = MainForm.ViewOf(state, () => true, canStart: () => throw new InvalidOperationException("not asked while up"), starting: false, startFailed: false);
        Assert.False(up.ServiceDown);
        Assert.NotNull(up.Answer);
        var down = MainForm.ViewOf(state, () => false, canStart: () => true, starting: false, startFailed: false);
        Assert.True(down.ServiceDown);
        Assert.True(down.CanStart);
        Assert.Same(state.Answer, down.Answer);
    }

    [Fact]
    public void ThePanelStartsItOnlyFromItsOwnButton()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string prices = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "MainForm.Prices.cs"));
        string deals = File.ReadAllText(Path.Combine(root, "src", "Gergur", "Shopping", "GlitchDeals.cs"));
        // One caller of StartAsync: the button's handler.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(prices, @"Deals\.StartAsync\("));
        Assert.Contains("start: () => _ = StartDealsAsync(),", prices);
        // Its starter is only ever run from Glitch Deals' own folder, never written by Gergur.
        Assert.Contains("internal string StartScript => Path.Combine(_dir, \"start.vbs\");", deals);
        Assert.DoesNotContain("WriteAllText(StartScript", deals);
    }
}
