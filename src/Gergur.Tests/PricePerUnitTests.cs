using Gergur.Shopping;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// The per-unit comparison and the links Glitch Deals answers with (see "Price check" in
/// CLAUDE.md): read from its answer, cleaned, and put in words in the panel.
/// </summary>
public sealed class PricePerUnitTests
{
    // An answer in the shape the service sends for a page that names its size, its store
    // links shortened and its product made up.
    private const string Answer = """
        {"status": "ok", "product": {"name": "Acme Deodorant 3 Pack", "matchedBy": "gtin", "confidence": "high"},
         "current": {"store": "Amazon", "price": 10.99, "currency": "USD", "quantity": "9 oz", "unitPrice": 1.2211, "unitLabel": "oz"},
         "offers": [
          {"store": "Shop A", "price": 3.97, "currency": "USD", "url": "https://a.example/p", "condition": "new", "inStock": null,
           "quantity": "3 oz", "unitPrice": 1.3233, "unitLabel": "oz", "comparePrice": 11.91},
          {"store": "Shop B", "price": 10.49, "currency": "USD", "url": "https://b.example/p", "condition": "new", "inStock": true,
           "quantity": "9 oz", "unitPrice": 1.1656, "unitLabel": "oz", "comparePrice": 10.49},
          {"store": "Shop C", "price": 4.50, "currency": "USD", "url": "https://c.example/p", "condition": "new", "inStock": null,
           "quantity": "2 count", "unitPrice": 2.25, "unitLabel": "count", "comparePrice": null}],
         "typical": {"price": 10.99, "count": 4, "forSize": "9 oz"},
         "history": [],
         "verdict": {"label": "typical", "vsTypicalPct": 0.0, "comparable": true, "atLowestSeen": false,
                     "cheaperAt": {"store": "Shop A", "price": 3.97, "url": "https://a.example/p", "comparePrice": 10.49, "saves": 0.50, "scaled": true}},
         "links": [{"name": "camelcamelcamel", "label": "Amazon price history", "url": "https://camelcamelcamel.com/product/B0ABCDEF12"}],
         "notes": ["Some stores sell a different size, so prices are compared per oz and scaled to this page's 9 oz"]}
        """;

    private static PriceAnswer Parsed() => GlitchDeals.Parse(Answer)!;

    [Fact]
    public void TheNewFieldsAreReadFromTheAnswer()
    {
        var answer = Parsed();
        Assert.Equal("9 oz", answer.Current!.Quantity);
        Assert.Equal(1.2211m, answer.Current.UnitPrice);
        Assert.Equal("oz", answer.Current.UnitLabel);
        Assert.Equal(11.91m, answer.Offers![0].ComparePrice);
        Assert.Null(answer.Offers[2].ComparePrice);
        Assert.Equal("9 oz", answer.Typical!.ForSize);
        Assert.True(answer.Verdict!.CheaperAt!.Scaled);
        Assert.Equal(10.49m, answer.Verdict.CheaperAt.ComparePrice);
        var link = Assert.Single(answer.Links!);
        Assert.Equal("Amazon price history", link.Label);
        Assert.Equal("https://camelcamelcamel.com/product/B0ABCDEF12", link.Url);
    }

    [Fact]
    public void AnAnswerWithoutThemReadsAsBefore()
    {
        var answer = GlitchDeals.Parse("""{"status":"ok","current":{"store":"Shop","price":5,"currency":"USD"},"offers":[{"store":"A","price":4}]}""")!;
        Assert.Null(answer.Current!.UnitPrice);
        Assert.Null(answer.Offers![0].ComparePrice);
        Assert.Null(answer.Links);
        Assert.Equal("", PriceText.UnitLine(answer.Current));
        Assert.Equal("", PriceText.ScaledLine(answer.Offers[0], answer.Current));
    }

    [Fact]
    public void ThePagesPriceIsPutPerUnitUnderIt()
    {
        Assert.Equal("$1.22 / oz, 9 oz", PriceText.UnitLine(Parsed().Current));
        Assert.Equal("$0.50 / item", PriceText.UnitLine(new PricePoint("S", 5, "USD") { UnitPrice = 0.5m, UnitLabel = "count" }));
        Assert.Equal("", PriceText.UnitLine(new PricePoint("S", 5, "USD") { Quantity = "9 oz" }));
    }

    [Fact]
    public void AnOfferOfAnotherSizeIsScaledToThePages()
    {
        var answer = Parsed();
        Assert.Equal("3 oz, about $11.91 for your 9 oz", PriceText.ScaledLine(answer.Offers![0], answer.Current));
        // The same size: nothing to scale.
        Assert.Equal("", PriceText.ScaledLine(answer.Offers[1], answer.Current));
        // Sizes that cannot be compared (a count against ounces): nothing said.
        Assert.Equal("", PriceText.ScaledLine(answer.Offers[2], answer.Current));
    }

    [Fact]
    public void TheTypicalPriceSaysWhichSize()
    {
        Assert.Equal("Typical price for 9 oz", PriceText.VerdictLine(Parsed()));
        var good = Parsed() with { Verdict = Parsed().Verdict! with { Label = "good", VsTypicalPct = -16 } };
        Assert.Equal("Good price, 16% under typical for 9 oz", PriceText.VerdictLine(good));
        var withoutSize = Parsed() with { Typical = new PriceTypical(10.99m, 4) };
        Assert.Equal("Typical price", PriceText.VerdictLine(withoutSize));
    }

    [Fact]
    public void ACheaperStoreOfAnotherSizeSaysForTheSameAmount()
    {
        var answer = Parsed();
        Assert.Equal("About $0.50 less for the same amount at Shop A", PriceText.CheaperLine(answer));
        var plain = answer with { Verdict = answer.Verdict! with { CheaperAt = new PriceCheaper("Shop B", 10.49m, "https://b.example/p", 0.50m) } };
        Assert.Equal("$0.50 less at Shop B", PriceText.CheaperLine(plain));
        // Not comparable: no claim made.
        var other = answer with { Verdict = answer.Verdict! with { Comparable = false } };
        Assert.Equal("", PriceText.CheaperLine(other));
    }

    [Fact]
    public void AUnitPriceUnderADollarKeepsTheDecimalsThatTellPricesApart()
    {
        Assert.Equal("$0.031 / fl oz", PriceText.UnitLine(new PricePoint("S", 1, "USD") { UnitPrice = 0.031m, UnitLabel = "fl oz" }));
        Assert.Equal("$0.0312 / fl oz", PriceText.UnitLine(new PricePoint("S", 1, "USD") { UnitPrice = 0.03124m, UnitLabel = "fl oz" }));
        Assert.Equal("$0.50 / item", PriceText.UnitLine(new PricePoint("S", 1, "USD") { UnitPrice = 0.5m, UnitLabel = "Count" }));
        Assert.Equal("$1.22 / oz", PriceText.UnitLine(new PricePoint("S", 1, "USD") { UnitPrice = 1.2211m, UnitLabel = "oz" }));
    }

    [Fact]
    public void TheLinesFitThePanelWithTheirPointFirst()
    {
        // The rows are 308 px wide (the panel's 340 less its margins) at 96 dpi, one line each,
        // cut with an ellipsis: what matters must come first and the usual case must fit.
        // In pixels, as FlyoutPanel.MakeFont makes it at 96 dpi, whatever this machine's scale.
        using var font = new System.Drawing.Font("Segoe UI", 8.5f * 96 / 72f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
        int Width(string text) => System.Windows.Forms.TextRenderer.MeasureText(text, font).Width;
        var answer = Parsed();
        Assert.InRange(Width(PriceText.CheaperLine(answer)), 1, 308);
        var good = answer with { Verdict = answer.Verdict! with { Label = "good", VsTypicalPct = -16, AtLowestSeen = true }, History = [new PriceSeen(null, 12, null), new PriceSeen(null, 11, null)] };
        Assert.Equal("Good price, 16% under typical for 9 oz, lowest seen", PriceText.VerdictLine(good));
        Assert.InRange(Width(PriceText.VerdictLine(good)), 1, 308);
        // The longest size the service names, with every part of the verdict.
        var longest = good with { Typical = new PriceTypical(12, 4) { ForSize = "33.81 fl oz" }, Verdict = good.Verdict! with { VsTypicalPct = -99 } };
        Assert.InRange(Width(PriceText.VerdictLine(longest)), 1, 308);
        Assert.InRange(Width(PriceText.UnitLine(new PricePoint("S", 1, "USD") { UnitPrice = 0.0312m, UnitLabel = "fl oz", Quantity = "33.81 fl oz" })), 1, 308);
        Assert.InRange(Width(PriceText.ScaledLine(answer.Offers![0] with { Quantity = "33.81 fl oz" }, answer.Current! with { Quantity = "33.81 fl oz" } )), 1, 308);
        // The saving is first, so a long store name is what is cut.
        Assert.StartsWith("About $0.50 less", PriceText.CheaperLine(answer with { Verdict = answer.Verdict with { CheaperAt = answer.Verdict.CheaperAt! with { Store = new string('S', 150) } } }));
    }

    [Fact]
    public void ACheaperStoreWithNoSavingIsNotOne()
    {
        var answer = Parsed();
        var none = answer with { Verdict = answer.Verdict! with { CheaperAt = answer.Verdict.CheaperAt! with { Saves = 0 } } };
        Assert.Equal("", PriceText.CheaperLine(none));
        var dirty = GlitchDeals.Parse("{\"status\":\"ok\",\"verdict\":{\"comparable\":true,\"cheaperAt\":{\"store\":\"X\",\"saves\":-3,\"url\":\"javascript:1\"}}}")!;
        Assert.Null(dirty.Verdict!.CheaperAt!.Saves);
        Assert.Null(dirty.Verdict.CheaperAt.Url);
    }

    [Theory]
    [InlineData("file:///C:/x.html")]
    [InlineData("data:text/html,hi")]
    [InlineData("ftp://a.example/x")]
    [InlineData("/relative/path")]
    public void ALinkThatIsNotAWebPageIsDropped(string url)
    {
        var answer = GlitchDeals.Parse("{\"status\":\"ok\",\"links\":[{\"label\":\"L\",\"url\":" + System.Text.Json.JsonSerializer.Serialize(url) + "}]}")!;
        Assert.Empty(answer.Links!);
        Assert.False(PriceFlyout.Openable(url));
    }

    [Fact]
    public void ALinkTooLongOrWithoutAnAddressIsDropped()
    {
        string longUrl = "https://a.example/" + new string('x', 3000);
        var answer = GlitchDeals.Parse("{\"status\":\"ok\",\"links\":[{\"label\":\"Long\",\"url\":\"" + longUrl + "\"},{\"label\":\"None\",\"url\":null},{\"label\":\"Missing\"}]}")!;
        Assert.Empty(answer.Links!);
        Assert.False(PriceFlyout.Openable(longUrl));
    }

    [Fact]
    public void AnOfferThatOpensGooglesListSaysSo()
    {
        var answer = GlitchDeals.Parse("{\"status\":\"ok\",\"offers\":[{\"store\":\"A\",\"price\":5,\"url\":\"https://www.google.com/search?q=x\",\"direct\":false},{\"store\":\"B\",\"price\":6,\"url\":\"https://b.example/p\",\"direct\":true},{\"store\":\"C\",\"price\":7,\"url\":\"https://c.example/p\"}]}")!;
        Assert.Equal("Google's store list", PriceText.OfferDetail(answer.Offers![0], null));
        Assert.Equal("", PriceText.OfferDetail(answer.Offers[1], null));
        Assert.Equal("", PriceText.OfferDetail(answer.Offers[2], null));
        Assert.Equal("out of stock - Google's store list - used", PriceText.OfferDetail(answer.Offers[0] with { Condition = "used", InStock = false }, null));
        // The service's order is kept: it sorts cheapest for the page's amount first.
        Assert.Equal(["A", "B", "C"], PriceFlyout.OffersToList(answer).Select(o => o.Store));
    }

    [Fact]
    public void LinksAreOnlyWebPagesWithALabelAndAFew()
    {
        string json = "{\"status\":\"ok\",\"links\":["
            + "{\"name\":\"a\",\"label\":\"Price history\",\"url\":\"https://a.example/1\"},"
            + "{\"name\":\"b\",\"label\":\"Script\",\"url\":\"javascript:alert(1)\"},"
            + "{\"name\":\"c\",\"label\":\"\",\"url\":\"https://c.example/1\"},"
            + "{\"name\":\"d\",\"label\":\"Two\",\"url\":\"https://d.example/1\"},"
            + "{\"name\":\"e\",\"label\":\"Three\",\"url\":\"https://e.example/1\"},"
            + "{\"name\":\"f\",\"label\":\"Four\",\"url\":\"https://f.example/1\"}]}";
        // Read and cleaned (the panel no longer lists them: they are the Savings page's).
        var links = GlitchDeals.Parse(json)!.Links!;
        Assert.Equal(GlitchDeals.MaxLinks, links.Count);
        Assert.Equal("Price history", links[0].Label);
    }

    [Fact]
    public void SizesAndUnitsAreShortCleanLines()
    {
        string json = "{\"status\":\"ok\",\"current\":{\"price\":5,\"quantity\":\"9" + "\\n" + "oz " + new string('x', 100) + "\",\"unitPrice\":-1,\"unitLabel\":\"oz\"}}";
        var current = GlitchDeals.Parse(json)!.Current!;
        Assert.StartsWith("9 oz x", current.Quantity);
        Assert.True(current.Quantity!.Length <= 24);
        Assert.Null(current.UnitPrice);
    }
}
