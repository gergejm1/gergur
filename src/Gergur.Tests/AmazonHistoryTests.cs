using Gergur.Shopping;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// Amazon's price history from camelcamelcamel, as Glitch Deals answers it after Compare
/// prices on an Amazon page (see "Price check" in CLAUDE.md): read and cleaned, put in words in
/// the panel, and the full search told the ASIN.
/// </summary>
public sealed class AmazonHistoryTests
{
    // The shape the service sends, with figures of the kind its live run found and a made-up ASIN.
    private const string Answer = """
        {"status": "ok", "product": {"name": "Acme Deodorant 3 Pack", "matchedBy": "gtin", "confidence": "high"},
         "current": {"store": "Amazon", "price": 10.99, "currency": "USD"},
         "verdict": {"label": "good", "vsTypicalPct": null, "comparable": true, "atLowestSeen": false, "cheaperAt": null,
                     "basis": "amazonHistory", "vsAmazonAveragePct": -24.8, "nearAmazonLow": false},
         "amazonHistory": {"source": "camelcamelcamel", "url": "https://camelcamelcamel.com/product/B0ABCDEF12",
           "chart": "https://charts.camelcamelcamel.com/us/B0ABCDEF12/amazon.png", "currency": "USD",
           "rows": [
             {"type": "amazon", "label": "Amazon", "lowest": {"price": 8.38, "date": "2022-02-13"}, "highest": {"price": 21.31, "date": "2023-06-01"},
              "current": {"price": 10.99, "date": "2026-11-15"}, "average": 14.62},
             {"type": "new", "label": "3rd party new", "lowest": {"price": 7.99, "date": "2024-01-02"}, "highest": {"price": 29.95, "date": "2021-05-05"},
              "current": null, "average": 15.10},
             {"type": "used", "label": "3rd party used", "lowest": null, "highest": null, "current": null, "average": null}]}}
        """;

    private static PriceAnswer Parsed() => GlitchDeals.Parse(Answer)!;

    [Fact]
    public void AmazonsHistoryIsReadAndCleaned()
    {
        var answer = Parsed();
        Assert.Equal("amazonHistory", answer.Verdict!.Basis);
        Assert.Equal(-24.8, answer.Verdict.VsAmazonAveragePct);
        var history = answer.AmazonHistory!;
        Assert.Equal("https://camelcamelcamel.com/product/B0ABCDEF12", history.Url);
        Assert.Equal("USD", history.Currency);
        // The used line has nothing in it, and is left out.
        Assert.Equal(["amazon", "new"], history.Rows!.Select(r => r.Type));
        Assert.Equal(8.38m, history.Rows![0].Lowest!.Price);
        Assert.Equal(14.62m, history.Rows[0].Average);
    }

    [Fact]
    public void AnAnswerWithoutItReadsAsBefore()
    {
        var answer = GlitchDeals.Parse("""{"status":"ok","verdict":{"label":"good","comparable":true,"atLowestSeen":false}}""")!;
        Assert.Null(answer.AmazonHistory);
        Assert.Null(answer.Verdict!.Basis);
        Assert.Equal("", PriceText.AmazonLine(answer));
    }

    [Fact]
    public void ThePriceIsSaidAgainstAmazonsAverage()
        => Assert.Equal("25% under Amazon's average ($14.62)", PriceText.AmazonLine(Parsed()));

    [Fact]
    public void NearAmazonsLowestEverIsSaidWithWhenItWas()
    {
        var answer = Parsed() with { Verdict = Parsed().Verdict! with { NearAmazonLow = true } };
        Assert.Equal("Near Amazon's lowest ever ($8.38, Feb 2022)", PriceText.AmazonLine(answer));
    }

    [Fact]
    public void TheLinesFitThePanel()
    {
        // 308 px rows at 96 dpi, cut with an ellipsis (see PricePerUnitTests).
        using var font = new System.Drawing.Font("Segoe UI", 8.5f * 96 / 72f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
        int Width(string text) => System.Windows.Forms.TextRenderer.MeasureText(text, font).Width;
        var answer = Parsed() with { Verdict = Parsed().Verdict! with { NearAmazonLow = true } };
        Assert.InRange(Width(PriceText.AmazonLine(answer)), 1, 308);
        Assert.InRange(Width("99% under Amazon's average ($1,914.62)"), 1, 308);
    }

    [Fact]
    public void OnlyAmazonsOwnLineIsCalledAmazons()
    {
        // A history with third-party lines only: the table shows them, the verdict line says nothing.
        var answer = Parsed();
        var thirdParty = answer with { AmazonHistory = answer.AmazonHistory! with { Rows = [answer.AmazonHistory.Rows![1]] } };
        Assert.Equal("", PriceText.AmazonLine(thirdParty));
        Assert.True(PriceText.AmazonShown(thirdParty));
        var near = thirdParty with { Verdict = thirdParty.Verdict! with { NearAmazonLow = true } };
        Assert.Equal("", PriceText.AmazonLine(near));
    }

    [Fact]
    public void NearTheLowestWithoutALowestSaysTheAverage()
    {
        var answer = Parsed();
        var rows = answer.AmazonHistory!.Rows!.ToList();
        rows[0] = rows[0] with { Lowest = null };
        var noLowest = answer with { AmazonHistory = answer.AmazonHistory with { Rows = rows }, Verdict = answer.Verdict! with { NearAmazonLow = true } };
        Assert.Equal("25% under Amazon's average ($14.62)", PriceText.AmazonLine(noLowest));
    }

    [Fact]
    public void TheCurrencyIsTheHistorysElseThePagesElseItIsNotShown()
    {
        var answer = Parsed();
        var pageOnly = answer with { AmazonHistory = answer.AmazonHistory! with { Currency = null }, Current = answer.Current! with { Currency = "EUR" } };
        Assert.Equal("25% under Amazon's average (14.62 EUR)", PriceText.AmazonLine(pageOnly));
        Assert.Equal("EUR", PriceText.AmazonCurrency(pageOnly));
        var neither = pageOnly with { Current = pageOnly.Current! with { Currency = null } };
        Assert.False(PriceText.AmazonShown(neither));
        Assert.Equal("", PriceText.AmazonLine(neither));
    }

    [Fact]
    public void NotComparableShowsNoneOfIt()
    {
        var answer = Parsed() with { Verdict = Parsed().Verdict! with { Comparable = false } };
        Assert.False(PriceText.AmazonShown(answer));
        Assert.Equal("", PriceText.AmazonLine(answer));
        Assert.False(PriceText.AmazonShown(Parsed() with { Verdict = null }));
    }

    [Theory]
    [InlineData("Feb 13, 2022", "Feb 2022")]
    [InlineData("Oct 02, 2026", "Oct 2026")]
    [InlineData("Mar 1, 2022", "Mar 2022")]
    [InlineData("2022-03-01", "Mar 2022")]
    [InlineData("2022-12-31", "Dec 2022")]
    [InlineData("2022-01-01", "Jan 2022")]
    [InlineData("sometime in 2021", "sometime in 2021")]
    [InlineData("", "")]
    public void CamelcamelcamelsDatesAreReadAsAMonth(string date, string month)
        => Assert.Equal(month, PriceText.Month(date));

    [Fact]
    public void ThePanelHasOneWayOutBesidesItsOffers()
    {
        // The person asked for the panel to keep to this page's price, the verdict and the cheaper
        // offers, with one way out to the Savings page: Amazon's history table, camelcamelcamel's
        // page and the service's links are on the Savings page only. So the panel opens pages in
        // exactly two places, an offer row and Open Savings page. Its other spots open nothing:
        // Compare prices (or Try codes, or Start), a code row (copies the code) and Note an
        // account (asks which was used), asked for 2026-11-16.
        string panel = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "UI", "PriceFlyout.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(panel, @"_openOffer\("));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(panel, @"_openSearch\("));
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(panel, @"AddSpot\(").Count);
        // A code's row copies it, or at a checkout puts it in: it opens nothing.
        Assert.Matches(@"\(\) => \{ if \(checkout && !_view\.Trying\) _applyCode\(code\); else \{ _copyCode\(code\); _copied = code; \} Relayout\(\); \}", panel);
        Assert.Matches(@"_noteSpot = new HotSpot\([^;]*, _noteAccount, ", panel);
        Assert.Matches(@"var spot = new HotSpot\(bounds, Openable\(url\) \? \(\) => _openOffer\(url!\)", panel);
        Assert.Matches(@"\(\) => _openSearch\(query\), ""Open Savings page""", panel);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void ALongDateIsKeptWhole()
    {
        string json = Answer.Replace("\"2022-02-13\"", "\"Feb 13, 2022 (approximately, US time)\"");
        Assert.Equal("Feb 13, 2022 (approximately, US time)", GlitchDeals.Parse(json)!.AmazonHistory!.Rows![0].Lowest!.Date);
    }

    [Fact]
    public void ItsPageMayBeOnASubdomain()
    {
        string json = Answer.Replace("https://camelcamelcamel.com/product/B0ABCDEF12", "https://www.camelcamelcamel.com/product/B0ABCDEF12");
        Assert.Equal("https://www.camelcamelcamel.com/product/B0ABCDEF12", GlitchDeals.Parse(json)!.AmazonHistory!.Url);
    }

    [Fact]
    public void TheStoresAreThePageReadersStores()
    {
        var map = System.Text.RegularExpressions.Regex.Match(ProductPage.ReadScript, "const amazonCurrencies = \\{([^}]*)\\}");
        Assert.True(map.Success);
        var keys = System.Text.RegularExpressions.Regex.Matches(map.Groups[1].Value, "\"([a-z.]+)\":").Select(m => m.Groups[1].Value).Order().ToList();
        Assert.Equal(GlitchDeals.AmazonStores.Order().ToList(), keys);
    }

    [Theory]
    [InlineData("http://camelcamelcamel.com@evil.example/product/B0ABCDEF12")]
    [InlineData("https://camelcamelcamel.com@evil.example/")]
    [InlineData("http://camelcamelcamel.com/product/B0ABCDEF12")]
    [InlineData("https://camelcamelcamel.com.evil.example/product/B0ABCDEF12")]
    [InlineData("https://evil.example/camelcamelcamel.com")]
    [InlineData("javascript:alert(1)")]
    public void ItsPageIsOnlyCamelcamelcamelsOverHttps(string url)
    {
        string json = Answer.Replace("https://camelcamelcamel.com/product/B0ABCDEF12", url);
        Assert.Null(GlitchDeals.Parse(json)!.AmazonHistory!.Url);
    }

    [Fact]
    public void AnUnknownKindOfLineOrTwoOfOneKindAreNotShownTwice()
    {
        string json = """
            {"status":"ok","amazonHistory":{"currency":"usd","rows":[
              {"type":"amazon","average":10},{"type":"amazon","average":99},{"type":"bogus","average":5},{"type":"new","average":-3}]}}
            """;
        var history = GlitchDeals.Parse(json)!.AmazonHistory!;
        var row = Assert.Single(history.Rows!);
        Assert.Equal(10m, row.Average);
        Assert.Equal("USD", history.Currency);
        Assert.Null(GlitchDeals.Parse("""{"status":"ok","amazonHistory":{"rows":[]}}""")!.AmazonHistory);
    }

    [Theory]
    [InlineData("https://www.amazon.com/dp/B0ABCDEF12", "amazon.com")]
    [InlineData("https://www.amazon.co.uk/x/dp/B0ABCDEF12", "amazon.co.uk")]
    [InlineData("https://smile.amazon.de/dp/B0ABCDEF12", "amazon.de")]
    [InlineData("https://www.amazon.example.com/dp/B0ABCDEF12", null)]
    [InlineData("https://www.amazon.xyz/dp/B0ABCDEF12", null)]
    [InlineData("https://www.amazon.co.uk.evil.example/dp/B0ABCDEF12", null)]
    [InlineData("https://www.amazon.com.be/dp/B0ABCDEF12", "amazon.com.be")]
    [InlineData("https://shop.example/p", null)]
    public void TheAmazonStoreIsToldFromTheAddress(string url, string? domain)
        => Assert.Equal(domain, GlitchDeals.AmazonDomainOf(url));

    [Theory]
    [InlineData("B0ABCDEF12", "amazon.com", "&asin=B0ABCDEF12")]
    [InlineData("B0ABCDEF12", "amazon.co.uk", "&asin=B0ABCDEF12&amazon=amazon.co.uk")]
    [InlineData("B0ABCDEF12", null, "&asin=B0ABCDEF12")]
    [InlineData("AP12-128", "amazon.com", "")]
    [InlineData(null, "amazon.de", "")]
    [InlineData("B0ABCDEF12", "amazon.co.uk&x=1", "&asin=B0ABCDEF12")]
    [InlineData("B0ABCDEF12", "amazon.xyz", "&asin=B0ABCDEF12")]
    [InlineData("B0ABCDEF12", "amazon.co.uk\n", "&asin=B0ABCDEF12")]
    [InlineData("b0abcdef12", "amazon.de", "&asin=B0ABCDEF12&amazon=amazon.de")]
    [InlineData("B0ABCDEF12\n", null, "")]
    public void TheFullSearchIsToldTheAsinOnAmazonOnly(string? asin, string? amazon, string expected)
        => Assert.Equal(expected, GlitchDeals.AmazonPart(asin, amazon));

    [Fact]
    public void TheFullSearchAddressCarriesItBeforeTheToken()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gergur-amazon-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "port.txt"), "24110\n");
            File.WriteAllText(Path.Combine(dir, "token.txt"), "abcdef0123456789abcdef0123456789\n");
            using var deals = new GlitchDeals(dir);
            Assert.Equal("http://127.0.0.1:24110/app?q=Acme&run=1&asin=B0ABCDEF12&amazon=amazon.co.uk#token=abcdef0123456789abcdef0123456789",
                deals.FullSearchUrl("Acme", run: true, "B0ABCDEF12", "amazon.co.uk"));
            Assert.Equal("http://127.0.0.1:24110/app?q=Acme&run=1#token=abcdef0123456789abcdef0123456789", deals.FullSearchUrl("Acme", run: true));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
