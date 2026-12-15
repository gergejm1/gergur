using Gergur.Shopping;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// Amazon's price range on the price panel (asked for 2026-11-15: camelcamelcamel on the panel
/// without opening the Savings page): read from a plain lookup, cleaned, drawn as a bar with
/// today's price on it, and put in words.
/// </summary>
public sealed class AmazonRangeTests
{
    // The shape Glitch Deals sends, with the figures of its own example and a made-up ASIN.
    private const string Answer = """
        {"status": "ok", "product": {"name": "Each Deodorant"},
         "current": {"store": "Amazon", "price": 25.98, "currency": "USD"},
         "verdict": {"label": "good", "comparable": true, "atLowestSeen": false, "cheaperAt": null, "basis": "amazonHistory"},
         "amazonHistoryPending": false,
         "amazonRange": {"label": "3rd party new", "lowest": {"price": 23.80, "date": "Jan 12, 2025"}, "average": 34.01,
           "highest": {"price": 40.00, "date": "Jun 27, 2026"}, "current": 25.98, "position": 0.135, "vsAveragePct": -23.6,
           "atLowest": false, "url": "https://camelcamelcamel.com/product/B0ABCDEF12",
           "chart": "https://charts.camelcamelcamel.com/us/B0ABCDEF12/amazon.png"}}
        """;

    private static PriceAnswer Parsed(string text = Answer) => GlitchDeals.Parse(text)!;

    [Fact]
    public void TheRangeIsRead()
    {
        var range = Parsed().AmazonRange!;
        Assert.Equal("3rd party new", range.Label);
        Assert.Equal(23.80m, range.Lowest!.Price);
        Assert.Equal(40.00m, range.Highest!.Price);
        Assert.Equal(34.01m, range.Average);
        Assert.Equal(0.135, range.Position);
        Assert.Equal(-23.6, range.VsAveragePct);
        Assert.False(Parsed().AmazonHistoryPending);
    }

    [Fact]
    public void ItIsPutInWords()
    {
        var answer = Parsed();
        Assert.True(PriceText.RangeShown(answer));
        Assert.Equal("Amazon price history (3rd party new)", PriceText.RangeHead(answer.AmazonRange!));
        Assert.Equal("Low $23.80, Jan 2025", PriceText.RangeEnd("Low", answer.AmazonRange!.Lowest, "USD"));
        Assert.Equal("High $40.00, Jun 2026", PriceText.RangeEnd("High", answer.AmazonRange.Highest, "USD"));
        Assert.Equal("24% below Amazon's average of $34.01", PriceText.RangeLine(answer));
        // The bar says what the old single line said, so that line goes.
        Assert.Equal("", PriceText.AmazonLine(answer));
    }

    [Fact]
    public void AtItsLowestItSaysSo()
    {
        var answer = Parsed(Answer.Replace("\"atLowest\": false", "\"atLowest\": true"));
        Assert.Equal("Near its lowest on Amazon", PriceText.RangeLine(answer));
        var above = Parsed(Answer.Replace("-23.6", "12.4"));
        Assert.Equal("12% above Amazon's average of $34.01", PriceText.RangeLine(above));
        var level = Parsed(Answer.Replace("-23.6", "0.4"));
        Assert.Equal("About Amazon's average of $34.01", PriceText.RangeLine(level));
    }

    [Fact]
    public void TheMarksSitAlongTheBar()
    {
        var (today, average) = PriceText.RangeMarks(Parsed().AmazonRange!);
        Assert.Equal(0.135, today);
        Assert.Equal((34.01 - 23.80) / (40.00 - 23.80), average!.Value, 3);
        // No position: worked out from today's price.
        var (worked, _) = PriceText.RangeMarks(Parsed(Answer.Replace("\"position\": 0.135, ", "")).AmazonRange!);
        Assert.Equal((25.98 - 23.80) / (40.00 - 23.80), worked!.Value, 3);
        // One price all along: the middle.
        var flat = new AmazonRange(null, new AmazonPricePoint(5, null), 5, new AmazonPricePoint(5, null), 5, null, null, null);
        Assert.Equal((0.5, 0.5), ((double, double))PriceText.RangeMarks(flat)!);
    }

    [Theory]
    [InlineData("\"position\": 0.135", "\"position\": 7", 1.0)]
    [InlineData("\"position\": 0.135", "\"position\": -3", 0.0)]
    public void APositionOffTheBarIsKeptOnIt(string from, string to, double expected)
        => Assert.Equal(expected, Parsed(Answer.Replace(from, to)).AmazonRange!.Position);

    [Theory]
    [InlineData("\"price\": 23.80", "\"price\": 0")]       // no lowest
    [InlineData("\"price\": 40.00", "\"price\": 20.00")]   // highest under the lowest
    [InlineData("\"amazonRange\": {", "\"amazonRange\": null, \"x\": {")]
    public void NoRangeToDrawIsNone(string from, string to)
    {
        var answer = Parsed(Answer.Replace(from, to));
        Assert.Null(answer.AmazonRange);
        Assert.False(PriceText.RangeShown(answer));
        Assert.Equal("", PriceText.RangeLine(answer));
    }

    [Fact]
    public void AnAverageOutsideTheRangeIsDropped()
        => Assert.Null(Parsed(Answer.Replace("34.01", "99.00")).AmazonRange!.Average);

    [Fact]
    public void WithNoCurrencyKnownNothingIsDrawn()
        => Assert.False(PriceText.RangeShown(Parsed(Answer.Replace(", \"currency\": \"USD\"", ""))));

    [Fact]
    public void PendingIsRead()
        => Assert.True(Parsed(Answer.Replace("\"amazonHistoryPending\": false", "\"amazonHistoryPending\": true")).AmazonHistoryPending);

    [Fact]
    public void TheLinesFitThePanel()
    {
        var answer = Parsed(Answer.Replace("3rd party new", new string('x', 60)));
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        using var font = new Font("Segoe UI", 8.5f);
        // Drawn with an ellipsis past 308 px; the ordinary lines must fit whole.
        foreach (var line in new[] { PriceText.RangeLine(Parsed()), PriceText.RangeHead(Parsed().AmazonRange!), "Near its lowest on Amazon" })
            Assert.InRange(TextRenderer.MeasureText(g, line, font).Width, 1, 308);
        Assert.NotEmpty(PriceText.RangeHead(answer.AmazonRange!));
    }

    private static PriceAnswer Pending(bool pending) => Parsed() with { AmazonHistoryPending = pending };

    [Fact]
    public async Task ThePendingHistoryIsFollowedUntilItArrives()
    {
        PriceAnswer? current = Pending(true);
        int asks = 0;
        var answers = new Queue<PriceAnswer?>([Pending(true), Pending(false)]);
        await MainForm.FollowPendingAsync(() => current, () => true,
            () => { asks++; return Task.FromResult(answers.Dequeue()); },
            a => current = a, () => Task.CompletedTask, 20);
        Assert.Equal(2, asks);
        Assert.False(current!.AmazonHistoryPending);
    }

    [Fact]
    public async Task TheFollowIsBounded()
    {
        PriceAnswer? current = Pending(true);
        int asks = 0;
        await MainForm.FollowPendingAsync(() => current, () => true,
            () => { asks++; return Task.FromResult<PriceAnswer?>(Pending(true)); },
            a => current = a, () => Task.CompletedTask, 20);
        Assert.Equal(20, asks);
    }

    [Fact]
    public async Task TheFollowStopsForAComparisonAFailureOrANewerAnswer()
    {
        // A comparison (or the page moving on) before an ask: nothing asked.
        PriceAnswer? current = Pending(true);
        int asks = 0;
        await MainForm.FollowPendingAsync(() => current, () => false,
            () => { asks++; return Task.FromResult<PriceAnswer?>(Pending(false)); }, a => current = a, () => Task.CompletedTask, 20);
        Assert.Equal(0, asks);

        // An ask that fails: stops, the answer kept.
        var kept = current;
        await MainForm.FollowPendingAsync(() => current, () => true,
            () => Task.FromResult<PriceAnswer?>(null), a => current = a, () => Task.CompletedTask, 20);
        Assert.Same(kept, current);

        // A comparison that came and went while the ask was out: its answer is newer and stays.
        var compared = Pending(false);
        await MainForm.FollowPendingAsync(() => current, () => true,
            () => { current = compared; return Task.FromResult<PriceAnswer?>(Pending(true)); },
            a => current = a, () => Task.CompletedTask, 20);
        Assert.Same(compared, current);
    }

    [Fact]
    public void WithNoWordsOnTheBarTheAmazonLineStays()
    {
        // A range with no today and no average comparison: the bar has no line under it, so the
        // single line from the verdict is kept.
        string bare = Answer.Replace("\"current\": 25.98, \"position\": 0.135, \"vsAveragePct\": -23.6,", "")
            .Replace("\"basis\": \"amazonHistory\"}", "\"basis\": \"amazonHistory\", \"vsAmazonAveragePct\": -24.0}")
            .Replace("\"amazonHistoryPending\": false,", "\"amazonHistoryPending\": false, \"amazonHistory\": {\"currency\": \"USD\", \"rows\": [{\"type\": \"amazon\", \"average\": 34.01, \"lowest\": {\"price\": 23.80}}]},");
        var answer = Parsed(bare);
        Assert.Equal("", PriceText.RangeLine(answer));
        Assert.Equal("24% under Amazon's average ($34.01)", PriceText.AmazonLine(answer));
    }

    [Fact]
    public void TheChartIsNeverLoadedAndThePollStaysPlain()
    {
        // The chart would tell camelcamelcamel's chart server the product each time the panel
        // opened; the range is read, never its page or picture. The follow-up asks never compare.
        string root = RepoRoot();
        string panel = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "PriceFlyout.cs"));
        string deals = File.ReadAllText(Path.Combine(root, "src", "Gergur", "Shopping", "GlitchDeals.cs"));
        string prices = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "MainForm.Prices.cs"));
        Assert.DoesNotContain("Chart", System.Text.RegularExpressions.Regex.Match(deals, @"record AmazonRange\([^;]*;").Value);
        Assert.DoesNotContain("Image.From", panel);
        var follow = System.Text.RegularExpressions.Regex.Match(prices, @"private async Task FollowAmazonHistoryAsync[\s\S]*?\n    }\n").Value;
        Assert.Contains("compare: false", follow);
        Assert.DoesNotContain("compare: true", follow);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
