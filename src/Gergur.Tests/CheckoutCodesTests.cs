using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Gergur.Shopping;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// Coupons, codes and welcome offers in the price check (asked for 2026-11-16): what Glitch
/// Deals answers about them, cleaned before use; what is sent to it; Try codes' choice of the
/// code to keep; and what the panel says. The page scripts themselves are run live, against a
/// made-up checkout (scratchpad/codeslive, see CLAUDE.md).
/// </summary>
public sealed class CheckoutCodesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gergur-tests", "codes-" + Guid.NewGuid().ToString("N"));
    private const string Token = "abcdef0123456789abcdef0123456789";

    public CheckoutCodesTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "port.txt"), "24110\n");
        File.WriteAllText(Path.Combine(_dir, "token.txt"), Token + "\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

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

    private const string Full = """
        {"status":"ok","product":{"name":"Kettle","matchedBy":"gtin","confidence":"high"},
         "current":{"store":"shop.example","price":24.5,"currency":"USD"},
         "offers":[{"store":"Quote Co","price":12,"currency":"USD","url":"https://q.example/","condition":"new","inStock":true,"quoteOnly":true,"checkedAt":null},
                   {"store":"Kettles","price":21.99,"googlePrice":23.49,"currency":"USD","url":"https://k.example/","condition":"new","inStock":true,
                    "seller":"Bob\u0007s","pageCondition":"Refurbished","shipping":0,"saleEnds":"2026-11-20","checkedAt":null},
                   {"store":"Odd","price":5,"currency":"USD","url":"https://o.example/","condition":"new","inStock":true,"saleEnds":"next week","shipping":-3,"checkedAt":null}],
         "history":[],"verdict":null,"notes":[],
         "pageCoupons":[{"text":"Save $5.00 with coupon","kind":"coupon","amountOff":5,"percentOff":null,"conditional":false,"priceAfter":19.5},
                        {"text":"20% off 2 items","kind":"weird","amountOff":null,"percentOff":250,"conditional":true,"priceAfter":-1},
                        null, {"text":"  ","kind":"coupon"}],
         "priceAfterCoupon":19.5,
         "storeCodes":{"store":"shop.example","source":"slickdeals","codes":[
             {"code":"save 10","post":"10% off","url":"javascript:x","posted":"2026-11-10T00:00:00Z","forThisProduct":true},
             {"code":"<script>","post":"bad","url":null,"posted":null,"forThisProduct":false},
             {"code":"AB","post":"too short","url":null,"posted":null,"forThisProduct":false}]},
         "storeCodesPending":false,
         "yourCodes":[{"code":"oldbad","first":null,"last":"2026-10-01T00:00:00Z","uses":1,"worked":false},{"code":"MINE5","first":null,"last":"2026-11-02T00:00:00Z","uses":3,"worked":true}],
         "tryCodes":["MINE5","save10","SAVE10","x y z","A1","B2C","C3D","D4E","E5F"],
         "signupOffers":["15% off your first order", "", "15% off your first order"],
         "yourSignups":[{"account":"Me@Example.com","first":null,"last":"2026-11-03T00:00:00Z","uses":1,"code":"welcome15","worked":true},{"account":"","uses":1}]}
        """;

    [Fact]
    public void WhatGlitchDealsSaysOfCodesAndOffersIsCleanedBeforeUse()
    {
        var answer = GlitchDeals.Parse(Full)!;

        var kettles = answer.Offers![1];
        Assert.Equal("Bob s", kettles.Seller);   // a control character is a space, as names are
        Assert.Equal("Refurbished", kettles.PageCondition);
        Assert.Equal(0m, kettles.Shipping);
        Assert.Equal("2026-11-20", kettles.SaleEnds);
        Assert.Equal(23.49m, kettles.GooglePrice);
        Assert.True(answer.Offers[0].Doubtful);
        Assert.False(kettles.Doubtful);
        var odd = answer.Offers[2];
        Assert.Null(odd.SaleEnds);   // not a day
        Assert.Null(odd.Shipping);   // not a charge

        var coupons = answer.PageCoupons!;
        Assert.Equal(2, coupons.Count);   // a null and a blank one left out
        Assert.Equal(19.5m, coupons[0].PriceAfter);
        Assert.Null(coupons[1].Kind);
        Assert.Null(coupons[1].PercentOff);
        Assert.Null(coupons[1].PriceAfter);
        Assert.Equal(19.5m, answer.PriceAfterCoupon);

        // Only codes as stores print them: upper case, no spaces, 3 to 30 of letters, digits, - or _.
        var posted = Assert.Single(answer.StoreCodes!.Codes!);
        Assert.Equal("SAVE10", posted.Code);
        Assert.Null(posted.Url);   // not a web page
        Assert.Equal(["OLDBAD", "MINE5"], answer.YourCodes!.Select(c => c.Code));
        Assert.Equal(["MINE5", "SAVE10", "XYZ", "B2C", "C3D"], answer.TryCodes);   // cleaned, once each, five at most
        Assert.Equal(["15% off your first order"], answer.SignupOffers);
        var used = Assert.Single(answer.YourSignups!);
        Assert.Equal("Me@Example.com", used.Account);
        Assert.Equal("WELCOME15", used.Code);
    }

    [Theory]
    [InlineData("save10", "SAVE10")]
    [InlineData(" save 10 ", "SAVE10")]
    [InlineData("TAKE-20_OFF", "TAKE-20_OFF")]
    [InlineData("AB", null)]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ12345", null)]
    [InlineData("SAVE\"10", null)]
    [InlineData("<script>", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyACodeAsStoresPrintThemIsEverTypedIn(string? code, string? clean)
        => Assert.Equal(clean, GlitchDeals.CleanCode(code));

    [Fact]
    public async Task ThePagesTextsGoWithALookupAndACheckoutIsLookedUpByItsAddressAlone()
    {
        var standIn = new StandIn((_, _) => Ok("""{"status":"unknown","offers":[],"notes":[]}"""));
        using var deals = new GlitchDeals(_dir, standIn);
        var product = new ProductInfo("Kettle", 24.5m, "USD", null, null);
        var texts = new PageTexts(["Save $5.00 with coupon"], ["15% off your first order"]);

        await deals.LookupAsync("https://shop.example/p/1", product, "shop.example", false, texts);
        await deals.LookupAsync("https://shop.example/checkout", null, "shop.example", compare: true, PageTexts.None);

        using (var sent = JsonDocument.Parse(standIn.Seen[0].Body))
        {
            Assert.Equal("Save $5.00 with coupon", sent.RootElement.GetProperty("pageCoupons")[0].GetString());
            Assert.Equal("15% off your first order", sent.RootElement.GetProperty("pageSignups")[0].GetString());
        }
        using (var sent = JsonDocument.Parse(standIn.Seen[1].Body))
        {
            // No product: no name, no price, never a comparison, and no empty lists.
            Assert.Equal("https://shop.example/checkout", sent.RootElement.GetProperty("url").GetString());
            foreach (string never in new[] { "title", "price", "compare", "pageCoupons", "pageSignups" })
                Assert.False(sent.RootElement.TryGetProperty(never, out _), never);
        }
    }

    [Fact]
    public async Task CodesAndAccountsAreNotedInGlitchDealsOnly()
    {
        var standIn = new StandIn((_, _) => Ok("""{"ok":true}"""));
        using var deals = new GlitchDeals(_dir, standIn);

        Assert.True(await deals.RecordCodeAsync("https://shop.example/checkout#pay", " take20 ", worked: true));
        Assert.True(await deals.RecordCodeAsync("https://shop.example/checkout", "MINE5", worked: null));
        Assert.False(await deals.RecordCodeAsync("https://shop.example/checkout", "<b>", worked: true));
        Assert.True(await deals.RecordSignupAsync("https://shop.example/", "me@example.com", worked: null));
        Assert.False(await deals.RecordSignupAsync("https://shop.example/", "   ", worked: null));

        Assert.Equal(3, standIn.Seen.Count);   // the two not worth noting sent nothing
        Assert.All(standIn.Seen, s => Assert.Equal("127.0.0.1", s.Request.RequestUri!.Host));
        Assert.Equal("/codes", standIn.Seen[0].Request.RequestUri!.AbsolutePath);
        using (var sent = JsonDocument.Parse(standIn.Seen[0].Body))
        {
            Assert.Equal("TAKE20", sent.RootElement.GetProperty("code").GetString());
            Assert.True(sent.RootElement.GetProperty("worked").GetBoolean());
            Assert.Equal("https://shop.example/checkout", sent.RootElement.GetProperty("url").GetString());
        }
        using (var sent = JsonDocument.Parse(standIn.Seen[1].Body))
            Assert.False(sent.RootElement.TryGetProperty("worked", out _));   // not known: left out
        Assert.Equal("/signups", standIn.Seen[2].Request.RequestUri!.AbsolutePath);
        Assert.Equal(Token, Assert.Single(standIn.Seen[2].Request.Headers.GetValues("X-GlitchDeals-Token")));
    }

    [Fact]
    public void TryCodesKeepsTheCodeThatTookMostOff()
    {
        Checkout.Tried[] tried = [new("A", 90m, false), new("B", 100m, true), new("C", 80m, false), new("D", null, false)];
        Assert.Equal("C", Checkout.Best(100m, tried)!.Code);
        Assert.Null(Checkout.Best(100m, [new("A", 100m, false), new("B", 120m, false)]));
        // A refused code is never kept, whatever the total read.
        Assert.Null(Checkout.Best(100m, [new("A", 50m, true)]));

        Assert.True(Checkout.Worked(100m, tried[0]));
        Assert.False(Checkout.Worked(100m, tried[1]));
        Assert.Null(Checkout.Worked(100m, new("E", 100m, false)));   // no change: not known
        Assert.Null(Checkout.Worked(null, tried[0]));
    }

    [Fact]
    public void WhatThePageScriptsAnswerIsCleaned()
    {
        static string Engine(string inner) => JsonSerializer.Serialize(inner);
        var texts = Checkout.ParseTexts(Engine("""{"coupons":["Save $5\n with coupon","Save $5 with coupon",3,""],"signups":["15% off your first order"]}"""));
        Assert.Equal(["Save $5 with coupon"], texts.Coupons);
        Assert.Equal(["15% off your first order"], texts.Signups);
        Assert.Same(PageTexts.None, Checkout.ParseTexts(null));
        Assert.Same(PageTexts.None, Checkout.ParseTexts("{\"not\":\"a string\"}"));
        var many = Checkout.ParseTexts(Engine(JsonSerializer.Serialize(new { coupons = Enumerable.Range(0, 20).Select(i => $"coupon {i}").ToArray() })));
        Assert.Equal(PageTexts.Most, many.Coupons.Count);

        var look = Checkout.ParseLook(Engine("""{"box":true,"apply":true,"total":"$1,299.50","refused":false,"applied":true}"""))!;
        Assert.Equal(new CodeBoxLook(true, true, 1299.50m, false, true), look);
        Assert.Equal(new CodeBoxLook(false, false, null, false, false), Checkout.ParseLook(Engine("""{"total":"free"}""")));
        Assert.Null(Checkout.ParseLook(Engine("[]")));
        Assert.Null(Checkout.ParseLook("garbage"));

        Assert.Equal("typed", Checkout.Said("\"typed\""));
        Assert.Null(Checkout.Said("12"));
        Assert.Equal("MYCODE", Checkout.CodeFrom("GERGUR_CODE:my code"));
        Assert.Null(Checkout.CodeFrom("GERGUR_CODE:<x>"));
        Assert.Null(Checkout.CodeFrom("GERGUR_ERR:MYCODE"));
    }

    [Fact]
    public void TheCodeIsWrittenIntoTheScriptAsAString()
    {
        // Codes are cleaned first; even one that was not could not end the string it is in.
        string script = Checkout.TypeScript("A\"B</script>");
        Assert.Contains("set.call(box, \"A\\u0022B\\u003C/script\\u003E\")", script);
        Assert.DoesNotContain("CODE_TEXT", script);
    }

    [Fact]
    public void TheScriptsNeverPressAnythingThatOrdersOrPays()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string source = File.ReadAllText(Path.Combine(root, "src", "Gergur", "Shopping", "Checkout.cs"));
        // A pin: buttons that read as ordering, paying or going on are refused even when they say apply.
        Assert.Contains("const NEVER = /place|order|pay|check.?out|continue|purchase|buy|confirm|submit.?order|complete|next|proceed|review/i;", source);
        Assert.Contains("&& test(w) && !NEVER.test(w)) return b;", source);
        // Never a gift card, card number, security code or PIN box.
        Assert.Contains("gift.?card", source);
        Assert.Contains("cvv", source);
        // Never Enter in the box (in a form that can submit the order); only its own button.
        string type = Checkout.TypeScript("SAVE10");
        Assert.DoesNotContain("Enter", type);
        Assert.DoesNotContain("submit()", type);
        Assert.DoesNotContain("requestSubmit", type);
        // Only the person's own presses are noted as their codes.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(Checkout.WatchScript, @"if \(!e\.isTrusted").Count);
        // The search for a box's buttons stops at an area holding another box.
        Assert.Contains("depth < 5 && !others(at, box)", source);
        // A button that submits a form is pressed only when the form is the box's own alone,
        // and never a link. (Run live against a promo Apply inside the order form: not pressed.)
        Assert.Contains("|| !safe(b, box)) continue;", source);
        Assert.Contains("const safe = (b, box) => !submits(b) || b.form === box.form && !others(b.form, box)", source);
        Assert.DoesNotContain("[role=\"button\"], a')", source);
        // Never a stored-value box.
        Assert.Contains("voucher|store.?credit|balance|reward|loyalty|points", source);
    }

    [Fact]
    public void ThePanelSaysWhatEachOfferIsAndListsCodesBestFirst()
    {
        var answer = GlitchDeals.Parse(Full)!;
        string kettles = PriceText.OfferDetail(answer.Offers![1], answer.Current);
        Assert.Contains("refurbished", kettles);
        Assert.Contains("sold by Bob s", kettles);
        Assert.Contains("free shipping", kettles);
        Assert.Contains("sale ends Nov 20", kettles);
        Assert.Contains("Google said $23.49", kettles);
        Assert.StartsWith("quote only", PriceText.OfferDetail(answer.Offers[0], answer.Current));
        Assert.Equal("price in cart", PriceText.OfferDetail(new PriceOffer("X", 5m, "USD", null, "new", true, null) { PriceInCart = true }, null));

        // Offers that are not a price to buy at go last.
        Assert.Equal(["Kettles", "Odd", "Quote Co"], PriceFlyout.OffersToList(answer).Select(o => o.Store));

        Assert.Equal("$19.50 after", PriceText.CouponSide(answer.PageCoupons![0], "USD"));
        Assert.Equal("terms apply", PriceText.CouponSide(answer.PageCoupons[1], "USD"));
        Assert.Equal("with subscription", PriceText.CouponSide(new PageCoupon("x", "subscribe", 1, null, false, 4), "USD"));

        // Yours that worked first; one that failed for you never listed, even when posted.
        var rows = PriceText.CodeRows(answer with { StoreCodes = answer.StoreCodes! with { Codes = [.. answer.StoreCodes.Codes!, new PostedCode("OLDBAD", "x", null, null, false)] } }, 4);
        Assert.Equal(["MINE5", "SAVE10"], rows.Select(r => r.Code));
        Assert.Equal("worked for you", rows[0].Tag);
        Assert.StartsWith("used 3 times", rows[0].Line);
        Assert.Equal("for this product", rows[1].Tag);

        Assert.StartsWith("Used here: Me@Example.com (Nov ", PriceText.SignupLine(answer.YourSignups![0]));
        Assert.EndsWith(", worked)", PriceText.SignupLine(answer.YourSignups[0]));
        Assert.True(PriceText.WelcomeShown(answer));
        Assert.False(PriceText.WelcomeShown(answer with { SignupOffers = [], YourSignups = null }));
    }

    [Fact]
    public void ACheckoutOffersTryCodesOnlyWithItsBoxItsApplyAndCodesToTry()
    {
        var answer = GlitchDeals.Parse(Full)!;
        MainForm.PriceState Checkout(CodeBoxLook box) => new(null!, "https://shop.example/checkout") { Read = true, Checkout = true, Box = box, Answer = answer };
        var ready = new CodeBoxLook(true, true, 100m, false, false);

        var view = MainForm.ViewOf(Checkout(ready), () => true, () => true, false, false);
        Assert.True(view.Checkout);
        Assert.True(view.CanTry);
        Assert.Equal("Checkout at shop.example", view.Headline);
        Assert.Equal("5 codes to try.", view.Detail);
        Assert.False(view.CanCompare);
        Assert.Null(view.SearchQuery);

        // A box with no Apply found at first may be one shown late: Try codes looks again and says why.
        Assert.True(MainForm.ViewOf(Checkout(ready with { Apply = false }), () => true, () => true, false, false).CanTry);
        Assert.False(MainForm.ViewOf(Checkout(ready), () => false, () => true, false, false).CanTry);
        var trying = Checkout(ready);
        trying.Trying = true;
        trying.TryLine = "Trying SAVE10 (1 of 5)...";
        var busy = MainForm.ViewOf(trying, () => true, () => true, false, false);
        Assert.False(busy.CanTry);
        Assert.True(busy.Trying);
        Assert.Equal("Trying SAVE10 (1 of 5)...", busy.TryLine);
        var none = Checkout(ready);
        none.Answer = answer with { TryCodes = [] };
        Assert.False(MainForm.ViewOf(none, () => true, () => true, false, false).CanTry);
        Assert.Equal("No codes known for this store yet.", MainForm.CheckoutDetail(none.Answer));
        Assert.Equal("Looking for codes for this store...", MainForm.CheckoutDetail(none.Answer with { StoreCodesPending = true }));
        Assert.True(MainForm.StillReading(none.Answer with { StoreCodesPending = true }));
        Assert.False(MainForm.StillReading(none.Answer));

        // Unanswered, it is still a checkout, not "no product on this page".
        var unanswered = Checkout(ready);
        unanswered.Answer = null;
        var said = MainForm.ViewOf(unanswered, () => true, () => true, false, false);
        Assert.True(said.Checkout);
        Assert.False(said.CanTry);
        Assert.Equal("Checkout at shop.example", said.Headline);
        Assert.StartsWith("Glitch Deals did not answer", said.Detail);
        Assert.True(MainForm.ViewOf(unanswered, () => false, () => true, false, false).ServiceDown);
    }

    [Fact]
    public void TryCodesStartsOnlyOnAnEmptyBoxWithItsApplyAndATotal()
    {
        var ready = new CodeBoxLook(true, true, 100m, false, false);
        Assert.Null(Checkout.WontStart(ready));
        Assert.Contains("code box", Checkout.WontStart(null));
        Assert.Contains("code box", Checkout.WontStart(ready with { Box = false }));
        Assert.Contains("Apply", Checkout.WontStart(ready with { Apply = false }));
        Assert.Contains("applied already", Checkout.WontStart(ready with { Applied = true }));
        // The person's own code typed in the box is never replaced.
        Assert.Contains("in the box already", Checkout.WontStart(ready with { Filled = true }));
        Assert.Contains("total", Checkout.WontStart(ready with { Total = null }));
    }

    [Fact]
    public void AnOldRefusalIsNotTakenForTheNewCodes()
    {
        var before = new CodeBoxLook(true, true, 100m, true, false) { Note = "Apply Sorry, this code is invalid." };
        // The same words still up (the store has not answered yet): not refused.
        Assert.False(Checkout.RefusedNow(before, before, 100m));
        // New words saying so, the total the same: refused.
        Assert.True(Checkout.RefusedNow(before, before with { Note = "Apply SAVE10 is not valid." }, 100m));
        // The total went down: taken, whatever the words.
        Assert.False(Checkout.RefusedNow(before, before with { Note = "Apply SAVE10 is not valid.", Total = 90m }, 100m));
        Assert.False(Checkout.RefusedNow(before, new CodeBoxLook(true, true, 100m, false, false) { Note = "Apply" }, 100m));
    }

    [Fact]
    public void OnlyACodeThePageShowsAsTheOneTypedIsEverRemoved()
    {
        var applied = new CodeBoxLook(true, true, 100m, false, true) { Note = "Remove Code TAKE20 applied" };
        Assert.True(Checkout.Ours(applied, "TAKE20", 100m));
        // Applied, but another code (the person's, or the page's own): not ours to remove.
        Assert.False(Checkout.Ours(applied, "SAVE10", 100m));
        Assert.True(Checkout.Ours(applied with { Applied = false, Note = "" }, "SAVE10", 120m));   // the total went down
        Assert.False(Checkout.Ours(new CodeBoxLook(true, true, 100m, false, false), "SAVE10", 100m));
    }

    [Fact]
    public void ThePanelListsLessToFitTheScreenButKeepsItsButtons()
    {
        var all = PriceFlyout.Step(0);
        Assert.Equal((PriceFlyout.MaxOffers, PriceFlyout.MaxCoupons, PriceFlyout.MaxCodeRows, PriceFlyout.MaxWelcome, 2, true), all);
        var fewer = PriceFlyout.Step(1);
        var least = PriceFlyout.Step(2);
        Assert.True(fewer.Offers < all.Offers && fewer.Codes < all.Codes && fewer.Coupons < all.Coupons);
        Assert.True(least.Offers < fewer.Offers && !least.Chart && least.Notes == 0);
        Assert.Equal(least, PriceFlyout.Step(3));
    }

    [Fact]
    public void ACodeAppliedIsKeptOnlyFromThePersonsOwnTabsWhileThePriceCheckIsOn()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string codes = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "MainForm.Codes.cs"));
        string form = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "MainForm.cs"));
        string tab = File.ReadAllText(Path.Combine(root, "src", "Gergur", "Tabs", "Tab.cs"));
        // Pins: the tab raises it for the page's message; the window keeps it only for the
        // person's own tab of a shop, the price check on, and never during Try codes.
        Assert.Contains("else if (Shopping.Checkout.CodeFrom(message) is { } code)", tab);
        Assert.Contains("await core.AddScriptToExecuteOnDocumentCreatedAsync(Shopping.Checkout.WatchScript);", tab);
        Assert.Contains("tab.CodeApplied += (_, applied) => OnCodeApplied(tab, applied.Url, applied.Code);", form);
        Assert.Contains("if (_session is not { } session || !_priceShown || !Readable(tab) || !IsShopAddress(url) || !SamePage(tab.Url, url))", codes);
        Assert.Contains("if (_prices.TryGetValue(tab, out var known) && known.Trying)", codes);
        Assert.Contains("if (_prices.TryGetValue(tab, out var trying) && trying.Trying)", codes);
        // One note at a time per tab, each code once in a while: a page can post the message at will.
        Assert.Contains("if (_codeNoting.Contains(tab) || _codeNoted.ContainsKey((tab, code)))", codes);
        // Try codes removes only a code the page still shows as the one it typed.
        Assert.Contains("if (now is null || !now.Note.Contains(applied, StringComparison.OrdinalIgnoreCase))", codes);
    }

    private static string Root() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public async Task ThePageScriptsChooseTheRightBoxCodesAndTotalOnStandInPages()
    {
        string dir = Path.Combine(_dir, "scripts");
        Directory.CreateDirectory(dir);
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(Root(), "src", "Gergur.Tests", "CheckoutScripts.harness.js"));
        foreach (var (name, script) in new[] { ("look.js", Checkout.LookScript), ("texts.js", Checkout.TextsScript) })
        {
            string file = Path.Combine(dir, name);
            File.WriteAllText(file, script);
            start.ArgumentList.Add(file);
        }
        using var node = Process.Start(start) ?? throw new InvalidOperationException("node did not start (it is needed by the checks)");
        var output = node.StandardOutput.ReadToEndAsync();
        var errors = node.StandardError.ReadToEndAsync();
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            try
            {
                await node.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                node.Kill(entireProcessTree: true);
                Assert.Fail("the harness did not finish in 30 seconds");
            }
        }
        string said = await output + await errors;
        Assert.True(node.ExitCode == 0, said);
        Assert.Contains("all passed", said);
    }

    [Fact]
    public void CodesThePagePrintsAreReadCleaned()
    {
        var texts = Checkout.ParseTexts(JsonSerializer.Serialize("""{"coupons":[],"signups":[],"codes":["BFF36","bff36","<x>","GPC40OFF1","AB",7]}"""));
        Assert.Equal(["BFF36", "GPC40OFF1"], texts.Codes);
        Assert.Empty(Checkout.ParseTexts(JsonSerializer.Serialize("""{"coupons":[],"signups":[]}""")).Codes);
        // The script asks for "promo code X" and the like, and keeps only a code as stores print them.
        Assert.Contains(@"(?:use|with|w\/|enter|apply)\s+(?:the\s+)?(?:promo\s+|coupon\s+)?code", Checkout.TextsScript);
        Assert.Contains("c !== c.toUpperCase()", Checkout.TextsScript);
    }

    [Fact]
    public void ThePagesAndCopiedCodesAreTriedFirstAndNeverOneThatFailed()
    {
        var served = PriceAnswer.Empty with
        {
            TryCodes = ["SAVE10", "TAKE20"],
            YourCodes = [new YourCode("OLDBAD", null, null, 1, false)],
        };
        var both = MainForm.WithLocalCodes(served, ["BFF36", "OLDBAD"], ["MINE5"]);
        Assert.Equal(["BFF36", "MINE5", "SAVE10", "TAKE20"], both.TryCodes);
        Assert.Same(served, MainForm.WithLocalCodes(served, [], []));
        var many = MainForm.WithLocalCodes(served, ["A111", "B222", "C333", "D444"], ["E555"]);
        // The page's own take three places at most: the person's and the service's still get theirs.
        Assert.Equal(["A111", "B222", "C333", "E555", "SAVE10"], many.TryCodes);
        // Refused here lately: neither listed nor tried, even with Glitch Deals saying nothing.
        var refused = MainForm.WithLocalCodes(served, ["BFF36"], [], ["BFF36", "SAVE10"]);
        Assert.Equal(["TAKE20"], refused.TryCodes);
        Assert.Empty(refused.PageCodes!);

        var rows = PriceText.CodeRows(both, 10);
        Assert.Equal(("BFF36", "on this page"), (rows[0].Code, rows[0].Tag));
        Assert.Equal(("MINE5", "you copied"), (rows[1].Code, rows[1].Tag));
        Assert.DoesNotContain(rows, r => r.Code == "OLDBAD");
    }

    [Fact]
    public void AnAnswerlessCheckoutWithItsOwnCodesCanStillTryThem()
    {
        var state = new MainForm.PriceState(null!, "https://secure.example.com/cart")
        {
            Read = true, Checkout = true, Answer = null,
            Texts = PageTexts.None with { Codes = ["BFF36"] },
        };
        var view = MainForm.ViewOf(state, () => true, () => true, false, false);
        Assert.True(view.Checkout);
        Assert.True(view.CanTry);
        Assert.Equal("1 code to try.", view.Detail);
        // With Glitch Deals down too: typed into the page, it needs nothing from it. It still says
        // Glitch Deals is down and offers to start it (the person found no Start on their cart).
        var down = MainForm.ViewOf(state, () => false, () => true, false, false);
        Assert.True(down.CanTry);
        Assert.True(down.ServiceDown);
        Assert.True(down.CanStart);
        Assert.Equal("Glitch Deals is not running.", down.Status);
        Assert.Equal("Starting Glitch Deals...", MainForm.ViewOf(state, () => false, () => true, true, false).Status);
        // A checkout answered before it went down: Start too, and no trying (results go to it).
        state.Answer = PriceAnswer.Empty;
        var hadAnswer = MainForm.ViewOf(state, () => false, () => true, false, false);
        Assert.True(hadAnswer.ServiceDown);
        Assert.False(hadAnswer.CanTry);
        Assert.True(hadAnswer.CanStart);
        Assert.Equal("Glitch Deals is not running.", hadAnswer.Status);
        // No starter yet, or a start that failed: it says what to do, as every other down view does.
        var noStarter = MainForm.ViewOf(state, () => false, () => false, false, false);
        Assert.False(noStarter.CanStart);
        Assert.Equal("Run python -m glitchdeals start once to set it up.", noStarter.Status);
        Assert.Equal("Did not start. Run python -m glitchdeals start.", MainForm.ViewOf(state, () => false, () => true, false, true).Status);
        // Each fits the panel's one status row (308 px of the small font at 96 dpi).
        using var small = new System.Drawing.Font("Segoe UI", 8.5f * 96 / 72f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
        foreach (var line in new[] { PriceView.CheckoutDownStatus(true, true, false), PriceView.CheckoutDownStatus(true, false, true), PriceView.CheckoutDownStatus(true, false, false), PriceView.CheckoutDownStatus(false, false, false) })
            Assert.True(System.Windows.Forms.TextRenderer.MeasureText(line, small).Width <= 308, line);
    }

    [Fact]
    public void ADownCheckoutKeepsTryCodesFirstAndStartsGlitchDealsSecond()
    {
        string panel = File.ReadAllText(Path.Combine(Root(), "src", "Gergur", "UI", "PriceFlyout.cs"));
        Assert.Contains("_compareSpot = _view.Checkout\n", panel.Replace("\r\n", "\n"));
        Assert.Contains("_searchSpot = _view is { Checkout: true, ServiceDown: true }\n            ? StartSpot(second)", panel.Replace("\r\n", "\n"));
        Assert.Contains("if ((!_view.ServiceDown || _view.Checkout) && _view.Status is { Length: > 0 })", panel);
    }

    [Fact]
    public void ACopiedCodeIsKeptForTheStoreNotTheAddress()
    {
        CopiedCodes.Clear();
        try
        {
            var now = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
            CopiedCodes.Note("", "https://www.newegg.com/p/123", "bff36", now);
            Assert.Equal(["BFF36"], CopiedCodes.For("", "https://secure.newegg.com/shop/cart", now));
            Assert.Empty(CopiedCodes.For("", "https://www.bestbuy.com/cart", now));
            Assert.Empty(CopiedCodes.For("", "https://secure.newegg.com/shop/cart", now + CopiedCodes.Kept + TimeSpan.FromMinutes(1)));
            CopiedCodes.Note("", "https://www.newegg.com/p/123", "<bad>", now);
            Assert.Empty(CopiedCodes.For("", "https://www.newegg.com/", now + CopiedCodes.Kept + TimeSpan.FromMinutes(2)));
            for (int i = 0; i < 8; i++)
                CopiedCodes.Note("", "https://shop.example/", "CODE" + i, now);
            Assert.Equal(CopiedCodes.Most, CopiedCodes.For("", "https://shop.example/", now).Count);
            Assert.Equal("CODE7", CopiedCodes.For("", "https://shop.example/", now)[0]);
            // Profiles share nothing: a code copied in one is not listed in another.
            Assert.Empty(CopiedCodes.For("p-1234abcd", "https://secure.newegg.com/shop/cart", now));
            // A code the store refused is remembered the same way.
            CopiedCodes.NoteRefused("", "https://www.newegg.com/cart", "BADONE1", now);
            Assert.Equal(["BADONE1"], CopiedCodes.RefusedAt("", "https://secure.newegg.com/shop/cart", now));
            Assert.Equal("example.co", CopiedCodes.StoreOf("https://www.example.co/x"));
            Assert.Equal("example.com", CopiedCodes.StoreOf("https://example.com/x"));
            Assert.Null(CopiedCodes.StoreOf("not an address"));
        }
        finally
        {
            CopiedCodes.Clear();
        }
    }

    [Fact]
    public void ACartIsReadAgainForItsCodesAsThePanelOpens()
    {
        // Newegg draws its cart's codes after the load (2026-11-16): the first read had none.
        string prices = File.ReadAllText(Path.Combine(Root(), "src", "Gergur", "UI", "MainForm.Prices.cs"));
        Assert.Contains("if (state is { Read: true, Product: null, Trying: false, Rereading: false })", prices);
        Assert.Contains("_ = LookForCheckoutAsync(state);", prices);
        int look = prices.IndexOf("private async Task LookForCheckoutAsync", StringComparison.Ordinal);
        Assert.True(look > 0);
        string body = prices[look..prices.IndexOf("private async Task LookUpAgainAsync", look, StringComparison.Ordinal)];
        Assert.Contains("Shopping.Checkout.TextsScript", body);
        Assert.Contains("state.Texts = Fresher(state.Texts, texts);", body);
        Assert.Contains("state.Checkout = was || box is { Box: true } || state.Texts.Codes.Count > 0;", body);
    }

    [Fact]
    public void AReadAgainKeepsWhatItFoundEmptyAndTakesWhatItFound()
    {
        var first = new PageTexts(["Save $5 with coupon"], []) { Codes = ["BFF36", "GAMING45"] };
        // A redraw half done: a coupon line, no codes yet. The codes stay.
        var half = MainForm.Fresher(first, new PageTexts(["Save $9 with coupon"], []));
        Assert.Equal(["BFF36", "GAMING45"], half.Codes);
        Assert.Equal(["Save $9 with coupon"], half.Coupons);
        // New codes replace the old.
        Assert.Equal(["NEW123"], MainForm.Fresher(first, PageTexts.None with { Codes = ["NEW123"] }).Codes);
        // Nothing found keeps everything.
        var none = MainForm.Fresher(first, PageTexts.None);
        Assert.Equal(first.Codes, none.Codes);
        Assert.Equal(first.Coupons, none.Coupons);
    }

    [Fact]
    public void ThePanelStaysForClicksInItsPageOnlyWhileItListsCodes()
    {
        string flyout = File.ReadAllText(Path.Combine(Root(), "src", "Gergur", "UI", "FlyoutPanel.cs"));
        Assert.Contains("&& !OnAnotherScreen(at) && !InOwnPage(at))", flyout);
        Assert.Contains("window.Bounds.Contains(at) && at.Y > _anchor.Bottom", flyout);
        string price = File.ReadAllText(Path.Combine(Root(), "src", "Gergur", "UI", "PriceFlyout.cs"));
        Assert.Contains("protected override bool StaysForPageClicks => _codeRows.Count > 0 || _view.Checkout;", price);
        // At a checkout a code's click puts it in, under Try codes' own rules; elsewhere it copies.
        Assert.Contains("if (checkout && !_view.Trying) _applyCode(code); else { _copyCode(code); _copied = code; }", price);
        string codes = File.ReadAllText(Path.Combine(Root(), "src", "Gergur", "UI", "MainForm.Codes.cs"));
        int one = codes.IndexOf("private async Task ApplyOneCodeAsync", StringComparison.Ordinal);
        Assert.True(one > 0);
        Assert.Contains("Shopping.Checkout.WontStart(first)", codes[one..]);
        // It types over only the code it typed itself, never the person's.
        Assert.Contains("first is { Filled: true, Applied: false } && first.Value is { } inBox && inBox == state.LastTyped", codes[one..]);
    }
}
