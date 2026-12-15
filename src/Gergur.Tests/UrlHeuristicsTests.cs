using Gergur.App;
using Xunit;

namespace Gergur.Tests;

public sealed class UrlHeuristicsTests
{
    [Theory]
    [InlineData("https://mixamo.com", "https://www.mixamo.com/")]
    [InlineData("https://mixamo.com/x?y=1#z", "https://www.mixamo.com/x?y=1#z")]
    [InlineData("http://example.org:8080/a", "http://www.example.org:8080/a")]
    [InlineData("https://www.mixamo.com", null)]
    [InlineData("https://WWW.mixamo.com", null)]
    [InlineData("http://router.lan", null)]
    [InlineData("http://printer.local", null)]
    [InlineData("http://192.168.1.1", null)]
    [InlineData("http://localhost:3000", null)]
    [InlineData("https://intranet", null)]
    [InlineData("https://user@example.org", null)]
    [InlineData("ftp://example.org", null)]
    [InlineData("not a url", null)]
    public void ATypedNameThatDoesNotExistIsTriedOnWww(string url, string? expected)
        => Assert.Equal(expected, UrlHeuristics.WwwAlternative(url));

    [Fact]
    public void OnlyTheTypedSitesOwnNavigationIsRetriedAndOnlyWhenItsNameWasNotFound()
    {
        var armed = ("https://mixamo.com", "https://www.mixamo.com/");
        var notFound = Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.HostNameNotResolved;
        Assert.Equal("https://www.mixamo.com/", Gergur.Tabs.Tab.WwwRetryFor(armed, 7, 7, false, notFound));
        // Another navigation, one never matched, a load that worked, or another failure: nothing.
        Assert.Null(Gergur.Tabs.Tab.WwwRetryFor(armed, 7, 8, false, notFound));
        Assert.Null(Gergur.Tabs.Tab.WwwRetryFor(armed, 0, 0, false, notFound));
        Assert.Null(Gergur.Tabs.Tab.WwwRetryFor(armed, 7, 7, true, notFound));
        Assert.Null(Gergur.Tabs.Tab.WwwRetryFor(armed, 7, 7, false, Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.CannotConnect));
        Assert.Null(Gergur.Tabs.Tab.WwwRetryFor(null, 7, 7, false, notFound));
    }

    [Fact]
    public void TheTypedNavigationClaimsTheRetryAndAnythingElseDisarmsIt()
    {
        (string, string)? armed = ("https://mixamo.com", "https://www.mixamo.com/");
        // The first start to the typed address claims it, the engine's trailing slash or not.
        Assert.Equal((armed, 5UL), Gergur.Tabs.Tab.ClaimWwwRetry(armed, 0, 1000, 1500, "https://mixamo.com/", 5));
        // Its own redirect-free restart keeps it; another navigation, even to the same address, does not.
        Assert.Equal((armed, 5UL), Gergur.Tabs.Tab.ClaimWwwRetry(armed, 5, 1000, 1500, "https://mixamo.com/", 5));
        Assert.Equal((((string, string)?)null, 0UL), Gergur.Tabs.Tab.ClaimWwwRetry(armed, 5, 1000, 1500, "https://mixamo.com/", 6));
        // A start elsewhere before it, or one long after arming (a navigation that never began).
        Assert.Equal((((string, string)?)null, 0UL), Gergur.Tabs.Tab.ClaimWwwRetry(armed, 0, 1000, 1500, "https://example.org/", 5));
        Assert.Equal((((string, string)?)null, 0UL), Gergur.Tabs.Tab.ClaimWwwRetry(armed, 0, 1000, 1000 + Gergur.Tabs.Tab.WwwRetryArmedFor + 1, "https://mixamo.com/", 5));
        Assert.Equal((((string, string)?)null, 0UL), Gergur.Tabs.Tab.ClaimWwwRetry(null, 0, 1000, 1500, "https://mixamo.com/", 5));
    }

    [Theory]
    [InlineData("https://mixamo.com", "https://mixamo.com/", true)]
    [InlineData("https://Mixamo.com", "https://mixamo.com/", true)]
    [InlineData("https://b\u00fccher.example", "https://xn--bcher-kva.example/", true)]
    [InlineData("https://mixamo.com", "https://www.mixamo.com/", false)]
    [InlineData("https://mixamo.com/a", "https://mixamo.com/b", false)]
    public void TheTypedAddressIsKnownInTheEnginesSpelling(string typed, string engine, bool same)
        => Assert.Equal(same, Gergur.Tabs.Tab.SameAddress(typed, engine));

    private const string Search = "https://duckduckgo.com/?q={0}";

    [Theory]
    [InlineData("https://example.com/path?a=1")]
    [InlineData("http://example.com")]
    [InlineData("about:blank")]
    [InlineData("file:///C:/temp/page.html")]
    public void FullUrlsPassThroughUntouched(string input)
        => Assert.Equal(input, UrlHeuristics.ToNavigableUrl(input, Search));

    [Theory]
    [InlineData("example.com", "https://example.com")]
    [InlineData("example.com/deep/path", "https://example.com/deep/path")]
    [InlineData("example.local.com", "https://example.local.com")]
    [InlineData("router.lan.example.org/x", "https://router.lan.example.org/x")]
    public void BareHostsGetHttps(string input, string expected)
        => Assert.Equal(expected, UrlHeuristics.ToNavigableUrl(input, Search));

    // A router's page or a dev server: on this machine or the home network, and usually with
    // no https at all. Sent to https://, a router was refused as "not secure" and could not
    // be reached (asked by the person, 2026-11-14).
    [Theory]
    [InlineData("192.168.1.1", "http://192.168.1.1")]
    [InlineData("192.168.0.1/login.html", "http://192.168.0.1/login.html")]
    [InlineData("10.0.0.138:8080", "http://10.0.0.138:8080")]
    [InlineData("localhost:3000", "http://localhost:3000")]
    [InlineData("localhost", "http://localhost")]
    [InlineData("router.local", "http://router.local")]
    [InlineData("fritz.box.lan", "http://fritz.box.lan")]
    [InlineData("app.localhost:5173", "http://app.localhost:5173")]
    [InlineData("nas.home.arpa", "http://nas.home.arpa")]
    [InlineData("admin@192.168.1.1", "http://admin@192.168.1.1")]
    public void LocalHostsGetHttp(string input, string expected)
        => Assert.Equal(expected, UrlHeuristics.ToNavigableUrl(input, Search));

    [Fact]
    public void AnAddressTypedWithItsSchemeIsKept()
    {
        Assert.Equal("https://192.168.1.1", UrlHeuristics.ToNavigableUrl("https://192.168.1.1", Search));
        Assert.Equal("http://example.com", UrlHeuristics.ToNavigableUrl("http://example.com", Search));
    }

    [Theory]
    [InlineData("what is rust")]
    [InlineData("3.14 pie recipe")] // has a dot but also a space → query
    [InlineData("singleword")]
    public void QueriesGoToSearch(string input)
    {
        var result = UrlHeuristics.ToNavigableUrl(input, Search);
        Assert.StartsWith("https://duckduckgo.com/?q=", result);
        Assert.DoesNotContain(" ", result);
    }
}
