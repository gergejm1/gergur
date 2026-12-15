using System.Net;
using Gergur.Shopping;
using Gergur.Tabs;

namespace Gergur.UI;

/// <summary>
/// The price check (see "Price check" in CLAUDE.md): a tag on the toolbar, while the setting is
/// on and in the person's windows only, that reads the product off the shop page in front and
/// asks Glitch Deals, the person's own price tracker on this computer, what it knows: the price
/// history it keeps for the page, and other stores' prices once Compare prices is pressed. A dot
/// on the tag says the price is good, or the lowest the page has shown.
/// </summary>
public sealed partial class MainForm
{
    private GlyphButton _priceButton = null!;
    private readonly ToolTip _priceTip = new();
    private PriceFlyout? _pricePanel;

    // Whether the tag is on the toolbar, kept here rather than read from Control.Visible, which is
    // false for every control until its window is first shown: an agent's window, never shown,
    // read as "already hidden" and kept reading pages.
    private bool _priceShown;

    // What the tag last showed, so that switching tabs does not rewrite it every time.
    private bool _priceDotShown;

    /// <summary>What is known of one tab's product page, for the address it was read at.</summary>
    internal sealed class PriceState(Tab tab, string url)
    {
        public Tab Tab { get; } = tab;
        public string Url { get; } = url;
        public bool Read { get; set; }
        public ProductInfo? Product { get; set; }
        public PriceAnswer? Answer { get; set; }
        public bool Comparing { get; set; }
        public bool Unanswered { get; set; }

        /// <summary>A follow of Amazon's history is under way for this page (one at a time).</summary>
        public bool Following { get; set; }

        /// <summary>The page's coupon and welcome-offer texts, sent with every lookup.</summary>
        public PageTexts Texts { get; set; } = PageTexts.None;

        /// <summary>No product, but a code box: a checkout, looked up by its address for the store's codes.</summary>
        public bool Checkout { get; set; }

        /// <summary>What the checkout showed when read: its code box, Apply button and total.</summary>
        public CodeBoxLook? Box { get; set; }

        /// <summary>Try codes is under way.</summary>
        public bool Trying { get; set; }

        /// <summary>What Try codes is doing or found, for the panel; null before it is pressed.</summary>
        public string? TryLine { get; set; }

        /// <summary>Try codes found a code that lowered the total.</summary>
        public bool TryGood { get; set; }

        /// <summary>The page is being read again as the panel opened (one at a time).</summary>
        public bool Rereading { get; set; }

        /// <summary>The code this panel typed into the page last: the only one it may type over.</summary>
        public string? LastTyped { get; set; }
    }

    // One per tab of this window, for the page it shows now; dropped when the tab goes.
    private readonly Dictionary<Tab, PriceState> _prices = new();

    /// <summary>How often a comparison is asked about while it runs, and for how long at most.</summary>
    internal static readonly TimeSpan ComparePoll = TimeSpan.FromSeconds(1.5);
    internal static readonly TimeSpan CompareLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A page read again when it showed no product yet (a shop adding its product data after
    /// the load), or still showed the one before (a shop changing pages without loading one).
    /// </summary>
    internal static readonly TimeSpan ReadRetry = TimeSpan.FromSeconds(1.5);
    internal const int ReadRetries = 2;

    private GlyphButton MakePriceButton()
    {
        var button = MakeToolButton(PriceGlyphs.Tag, 0);
        button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        button.AccessibleName = "Price check";
        _priceShown = PriceButtonShown(_settings.PriceCheck, _openedByAgent);
        button.Visible = _priceShown;
        button.Click += (_, _) => TogglePricePanel();
        _priceTip.SetToolTip(button, TagTip(dot: false));
        return button;
    }

    private static string TagTip(bool dot) => dot
        ? "Price check: a good price, or the lowest this page has shown. Click to see."
        : "Price check: this product's price history and other stores, from Glitch Deals.";

    /// <summary>Whether the tag is on the toolbar: the setting on, and a window of the person's.</summary>
    internal static bool PriceButtonShown(bool setting, bool agentWindow) => setting && !agentWindow;

    /// <summary>Puts the tag on the toolbar or takes it off, for the setting and whose window this is.</summary>
    private void SyncPriceButton()
    {
        bool shown = PriceButtonShown(_settings.PriceCheck, _openedByAgent);
        if (_priceShown == shown)
            return;
        _priceShown = shown;
        _priceButton.Visible = shown;
        if (!shown)
        {
            _pricePanel?.Dismiss();
            SetPriceDot(false);
            _prices.Clear();
        }
        LayoutToolbar();
        if (shown)
            OnPriceTabShown(Tabs?.ActiveTab);
    }

    /// <summary>
    /// Whether a tab's page is the person's own browsing, to be read: a tab an agent opened or
    /// has scripted is the agent's work, even in the person's window, and is left alone.
    /// </summary>
    internal static bool PersonsPage(string? agentName, bool agentScripted) => agentName is null && !agentScripted;

    private static bool Readable(Tab tab) => IsShopAddress(tab.Url) && PersonsPage(tab.AgentName, tab.AgentScriptedThisDocument);

    /// <summary>
    /// The tab in front changed, or its address did: the tag says what is known of that page,
    /// and a page already loaded is read now (one still loading is read when it has).
    /// </summary>
    private void OnPriceTabShown(Tab? active)
    {
        if (!_priceShown)
            return;
        if (_prices.Count > 0 && Tabs is { } tabs)
            foreach (var gone in _prices.Keys.Where(t => !tabs.AllTabs.Contains(t)).ToList())
                _prices.Remove(gone);
        if (active is null || !Readable(active))
        {
            if (active is not null)
                _prices.Remove(active);
            ShowPrice(null);
            return;
        }
        _prices.TryGetValue(active, out var known);
        if (known is not null && SamePage(known.Url, active.Url))
        {
            ShowPrice(known);
            return;
        }
        var state = new PriceState(active, active.Url);
        _prices[active] = state;
        ShowPrice(state);
        // Loaded already, at a new address: a shop that changes pages without loading one. Its
        // page may still hold the product before, so that one is not taken for this page's.
        if (!active.IsLoading)
            _ = ReadPriceAsync(state, before: known?.Product, beforeUrl: known?.Url);
    }

    /// <summary>A page finished loading: read it, if it is the one in front.</summary>
    private void OnPricePageLoaded(Tab tab)
    {
        if (!_priceShown || Tabs?.ActiveTab != tab || !Readable(tab))
            return;
        if (_prices.TryGetValue(tab, out var known) && SamePage(known.Url, tab.Url) && known.Read)
            return;
        var state = new PriceState(tab, tab.Url);
        _prices[tab] = state;
        ShowPrice(state);
        _ = ReadPriceAsync(state, before: null, beforeUrl: null);
    }

    /// <summary>
    /// Only shops on the web are read: never the browser's own pages, Glitch Deals' own, nor
    /// anything on this computer or the home network (an address by number, a name with no
    /// dot, a .local, .lan, .internal or .home.arpa name).
    /// </summary>
    internal static bool IsShopAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback)
            return false;
        string host = uri.IdnHost.TrimEnd('.');
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || IPAddress.TryParse(host, out _))
            return false;
        if (!host.Contains('.'))
            return false;
        // A .localhost name is left readable: the test instance serves its made-up shop there.
        string[] home = [".local", ".lan", ".internal", ".home.arpa"];
        return !home.Any(h => host.EndsWith(h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether two addresses are one page: the same but for the fragment (an anchor such as
    /// #reviews is the same product, and keeps what is known of it).
    /// </summary>
    internal static bool SamePage(string a, string b) => GlitchDeals.ForService(a) == GlitchDeals.ForService(b);

    /// <summary>
    /// Whether two addresses are one shop path, their queries aside (?ref= or ?color= on the
    /// same product).
    /// </summary>
    internal static bool SamePath(string? a, string? b)
        => a is not null && b is not null
           && Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
           && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.AbsolutePath == y.AbsolutePath;

    /// <summary>
    /// What one read of a page settles: the product, or that the page is read again
    /// (<c>Again</c>). <paramref name="before"/> is the product the tab showed at its address
    /// before. A product equal to it is taken only once the reads run out and the path is the
    /// one before (a parameter changed on the same product); at another path it is the page
    /// before, still in the document, and no price beats one recorded under the wrong address.
    /// A page with no product is read again too, for shops adding it after the load.
    /// </summary>
    internal static (ProductInfo? Product, bool Again) Settle(ProductInfo? read, ProductInfo? before, bool samePath, int attempt)
    {
        if (read is not null && read != before)
            return (read, false);
        if (attempt < ReadRetries)
            return (null, true);
        return read is not null && samePath ? (read, false) : (null, false);
    }

    /// <summary>
    /// Reads the product off the page and looks it up, without comparing: that records the
    /// price and sends nothing out. <paramref name="before"/> is the product the tab showed at
    /// <paramref name="beforeUrl"/>, which this page is not lightly taken to be (<see cref="Settle"/>).
    /// </summary>
    private async Task ReadPriceAsync(PriceState state, ProductInfo? before, string? beforeUrl)
    {
        if (_session is null)
            return;
        try
        {
            bool samePath = SamePath(beforeUrl, state.Url);
            ProductInfo? product;
            for (int attempt = 0; ; attempt++)
            {
                if (attempt > 0 || before is not null)
                {
                    await Task.Delay(ReadRetry);
                    if (!Current(state))
                        return;
                }
                string? json = await state.Tab.HearAsync(ProductPage.ReadScript, TimeSpan.FromSeconds(3));
                if (!Current(state))
                    return;
                (product, bool again) = Settle(ProductPage.Parse(json), before, samePath, attempt);
                if (!again)
                    break;
            }
            // Coupon and welcome-offer texts, for Glitch Deals to read; a checkout's code box.
            var texts = Shopping.Checkout.ParseTexts(await state.Tab.HearAsync(Shopping.Checkout.TextsScript, TimeSpan.FromSeconds(3)));
            if (!Current(state))
                return;
            CodeBoxLook? box = null;
            if (product is null)
            {
                box = Shopping.Checkout.ParseLook(await state.Tab.HearAsync(Shopping.Checkout.LookScript, TimeSpan.FromSeconds(3)));
                if (!Current(state))
                    return;
            }
            state.Read = true;
            state.Product = product;
            state.Texts = texts;
            state.Checkout = product is null && (box is { Box: true } || texts.Codes.Count > 0);
            state.Box = state.Checkout ? box : null;
            if (product is not null || state.Checkout)
            {
                // On the pool: finding the service reads its files, never on the window's thread.
                var answer = await LookUpAsync(state, compare: false);
                if (!Current(state))
                    return;
                state.Answer = answer;
                state.Unanswered = answer is null;
                ShowPrice(state);
                await FollowAmazonHistoryAsync(state);
                return;
            }
            ShowPrice(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The tab or window going while it read, or anything else unforeseen: nothing would
            // observe it (the read is not awaited), and the panel is not left on "Reading".
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: reading the page failed: {ex.GetType().Name}");
            state.Read = true;
            if (Current(state))
                ShowPrice(state);
        }
    }

    /// <summary>
    /// A lookup of the page as read: its product (none on a checkout), its texts, compared or
    /// not. On the pool, since finding the service reads its files. Null when unanswered.
    /// </summary>
    private Task<PriceAnswer?> LookUpAsync(PriceState state, bool compare)
    {
        if (_session is not { } session)
            return Task.FromResult<PriceAnswer?>(null);
        string site = Uri.TryCreate(state.Url, UriKind.Absolute, out var uri) ? uri.Host : "";
        var product = state.Product;
        var texts = state.Texts;
        return Task.Run(() => session.Deals.LookupAsync(state.Url, product, site, compare && product is not null, texts));
    }

    /// <summary>Whether Glitch Deals said to ask again shortly: Amazon's history, or the store's posted codes, still being read.</summary>
    internal static bool StillReading(PriceAnswer? answer) => answer is { AmazonHistoryPending: true } or { StoreCodesPending: true };

    /// <summary>How often a lookup is asked again while Glitch Deals fetches Amazon's history, and for how long at most.</summary>
    internal static readonly TimeSpan AmazonPoll = TimeSpan.FromSeconds(1);
    internal const int AmazonPolls = 20;

    /// <summary>
    /// On an Amazon page, while Glitch Deals says it is fetching Amazon's price history
    /// (<c>amazonHistoryPending</c>), the plain lookup asked again every second, 20 times at
    /// most, until the range is there. Plain lookups only: this never compares, and stops for a
    /// comparison, which answers for itself.
    /// </summary>
    private async Task FollowAmazonHistoryAsync(PriceState state)
    {
        if (state.Following || _session is null)
            return;
        state.Following = true;
        try
        {
            await FollowPendingAsync(
                answer: () => state.Answer,
                stillOn: () => Current(state) && !state.Comparing,
                lookup: () => LookUpAsync(state, compare: false),
                take: answer => { state.Answer = answer; ShowPrice(state); },
                wait: () => Task.Delay(AmazonPoll),
                most: AmazonPolls);
        }
        finally
        {
            state.Following = false;
            // Given up, or stopped for a comparison that did not bring it: the panel stops
            // saying it is reading, rather than saying so for good.
            if (StillReading(state.Answer) && !state.Comparing)
            {
                state.Answer = state.Answer! with { AmazonHistoryPending = false, StoreCodesPending = false };
                if (Current(state))
                    ShowPrice(state);
            }
        }
    }

    /// <summary>
    /// The follow itself, with everything it touches handed in so it can be tested: while the
    /// answer says Amazon's history is pending, wait, then ask again, at most <paramref name="most"/>
    /// times. Stops when the page is no longer the one in front (or a comparison started), an ask
    /// fails, or the answer changed while it asked (a comparison came and went meanwhile: its
    /// answer is newer and is kept).
    /// </summary>
    internal static async Task FollowPendingAsync(
        Func<PriceAnswer?> answer, Func<bool> stillOn, Func<Task<PriceAnswer?>> lookup,
        Action<PriceAnswer> take, Func<Task> wait, int most)
    {
        for (int i = 0; i < most && StillReading(answer()); i++)
        {
            await wait();
            if (!stillOn())
                return;
            var before = answer();
            var now = await lookup();
            if (!stillOn() || now is null || !ReferenceEquals(answer(), before))
                return;
            take(now);
        }
    }

    /// <summary>Compare prices: starts the comparison and asks after it until it is done, the panel up or not.</summary>
    private async Task ComparePricesAsync(PriceState state)
    {
        if (_session is null || state.Product is not { } product || state.Comparing || !Current(state))
            return;
        state.Comparing = true;
        ShowPrice(state);
        var until = DateTime.UtcNow + CompareLimit;
        try
        {
            while (Current(state))
            {
                // compare:true every time: the service starts it once and answers how it is going.
                var answer = await LookUpAsync(state, compare: true);
                if (!Current(state))
                    return;
                if (answer is not null)
                    state.Answer = answer;
                state.Unanswered = answer is null;
                if (answer is null || !answer.Pending || DateTime.UtcNow > until)
                    break;
                ShowPrice(state);
                await Task.Delay(ComparePoll);
            }
        }
        finally
        {
            state.Comparing = false;
            // Only for the page it was for: the tab may be on another product now, or the
            // window closing.
            if (Current(state))
            {
                ShowPrice(state);
                // A follow stopped for the comparison is taken up again if still pending.
                if (StillReading(state.Answer))
                    _ = FollowAmazonHistoryAsync(state);
            }
        }
    }

    /// <summary>Whether a read is still for the page in front of its tab.</summary>
    // The page by its address but for the fragment (SamePage), and still the person's own: a tab
    // an agent takes over after it was read sends nothing more, Compare prices included.
    private bool Current(PriceState state)
        => !_closing && !IsDisposed && _priceShown && _prices.TryGetValue(state.Tab, out var now) && now == state
           && SamePage(state.Tab.Url, state.Url) && Readable(state.Tab);

    private void SetPriceDot(bool dot)
    {
        if (_priceDotShown == dot)
            return;
        _priceDotShown = dot;
        _priceButton.Dot = dot ? Theme.Accent : null;
        _priceTip.SetToolTip(_priceButton, TagTip(dot));
    }

    /// <summary>Puts a page's state on the tag and, when it is the tab in front and the panel is up, in the panel.</summary>
    private void ShowPrice(PriceState? state)
    {
        if (state is not null && Tabs?.ActiveTab != state.Tab)
            return;
        SetPriceDot(state?.Answer?.WorthADot == true);
        // Only while the panel is on screen: opening it sets what it says. Whether Glitch Deals
        // is running reads its files, so that is asked only when the panel needs it.
        if (_pricePanel is { Visible: true } panel)
            panel.SetView(ViewOf(state, () => _session?.Deals.Running ?? false));
    }

    /// <summary>What the panel says for a page's state, and whether Glitch Deals is running (asked only when it matters).</summary>
    private PriceView ViewOf(PriceState? state, Func<bool> running)
    {
        var view = ViewOf(state, running, () => _session?.Deals.CanStart ?? false, _dealsStarting, _dealsStartFailed);
        // The status only while it runs: one read before it went down would say it still does.
        if (view.ServiceDown)
            _dealsStatus = null;
        return view.ServiceDown ? view : view with { Status = PriceText.StatusLine(_dealsStatus) };
    }

    /// <summary>
    /// The view for a page's state. While Glitch Deals is not running, every view but one with
    /// an answer says so and offers Start Glitch Deals (a page with no product included, so it
    /// can be started from anywhere): <paramref name="canStart"/> is its starter being there,
    /// asked only when it is down. An answer already had stays shown when it goes down, with
    /// Start Glitch Deals in place of Compare prices, which would only fail.
    /// </summary>
    internal static PriceView ViewOf(PriceState? state, Func<bool> running, Func<bool> canStart, bool starting, bool startFailed)
    {
        PriceView Down(string? headline)
        {
            bool can = canStart();
            return PriceView.NotRunning with
            {
                Headline = headline ?? PriceView.NotRunning.Headline,
                Detail = starting ? "Starting it..." : PriceView.NotRunningDetail(can, startFailed),
                CanStart = can,
                Starting = starting,
            };
        }
        bool up = running();
        if (state is { Read: true, Product: { } product, Answer: { } served })
        {
            var answer = LocalCodes(state, served);
            var shown = new PriceView(product.Name, "", answer, CanCompare: true, state.Comparing, answer.Product?.Name is { Length: > 0 } n ? n : product.Name);
            return up || state.Comparing ? shown : shown with { ServiceDown = true, CanStart = canStart(), Starting = starting };
        }
        if (state is { Read: true, Checkout: true } && (state.Answer is not null || HasLocalCodes(state)))
        {
            var codes = LocalCodes(state, state.Answer ?? PriceAnswer.Empty);
            string host = Uri.TryCreate(state.Url, UriKind.Absolute, out var at) ? at.Host : "this store";
            var shown = new PriceView("Checkout at " + host, CheckoutDetail(codes), codes, CanCompare: false, Comparing: false, SearchQuery: null)
            {
                Checkout = true,
                // The box is looked at again as Try codes starts, which says why when it cannot (a box shown late).
                // Typed into the page: needs no Glitch Deals when it gave no answer and the codes are the page's own.
                CanTry = (up || state.Answer is null) && !state.Trying && (codes.TryCodes?.Count ?? 0) > 0,
                Trying = state.Trying,
                TryLine = state.TryLine,
                TryGood = state.TryGood,
            };
            // Down, a checkout keeps Try codes for the page's own codes and offers Start beside it.
            if (up)
                return shown;
            bool can = canStart();
            return shown with
            {
                ServiceDown = true,
                CanStart = can,
                Starting = starting,
                Status = PriceView.CheckoutDownStatus(can, starting, startFailed),
            };
        }
        if (!up)
            return Down(state?.Product?.Name);
        // A checkout whose lookup went unanswered is still a checkout, not "no product".
        if (state is { Read: true, Checkout: true, Answer: null })
        {
            string host = Uri.TryCreate(state.Url, UriKind.Absolute, out var at) ? at.Host : "this store";
            return new PriceView("Checkout at " + host, "Glitch Deals did not answer. Try again in a moment.", null, false, false, null) { Checkout = true };
        }
        if (state is null)
            return PriceView.NotAProduct;
        if (!state.Read)
            return PriceView.Reading;
        if (state.Product is not { } named)
            return PriceView.NotAProduct;
        return PriceView.NoAnswer(named.Name) with { CanCompare = state.Unanswered, Comparing = state.Comparing };
    }

    private static bool HasLocalCodes(PriceState state)
        => state.Texts.Codes.Count > 0 || Shopping.CopiedCodes.For(state.Tab?.Profile, state.Url).Count > 0;

    /// <summary>The page's answer with this page's and this store's local codes in it (<see cref="WithLocalCodes"/>).</summary>
    internal static PriceAnswer LocalCodes(PriceState state, PriceAnswer answer)
        => WithLocalCodes(answer, state.Texts.Codes, Shopping.CopiedCodes.For(state.Tab?.Profile, state.Url),
            Shopping.CopiedCodes.RefusedAt(state.Tab?.Profile, state.Url));

    /// <summary>
    /// The service's answer with Gergur's own codes in it: the codes the page prints and the ones
    /// the person copied for this store lately. Tried first (the store's own word, then the
    /// person's pick), then the service's, five at most, never one that failed for the person
    /// (Glitch Deals' word, or refused here lately, <paramref name="refused"/>). The page's own take
    /// three places at most, so a page printing many does not push out the person's and the service's.
    /// </summary>
    internal static PriceAnswer WithLocalCodes(PriceAnswer answer, IReadOnlyList<string> page, IReadOnlyList<string> copied, IReadOnlyList<string>? refused = null)
    {
        if (page.Count == 0 && copied.Count == 0 && (refused is null || refused.Count == 0))
            return answer;
        var failed = (answer.YourCodes ?? []).Where(c => c.Worked == false).Select(c => c.Code).Concat(refused ?? []).ToHashSet();
        var pageOk = page.Where(c => !failed.Contains(c)).ToList();
        var copiedOk = copied.Where(c => !failed.Contains(c)).ToList();
        var tryThese = pageOk.Take(MostPageCodesTried).Concat(copiedOk).Concat(answer.TryCodes ?? [])
            .Where(c => !failed.Contains(c)).Distinct().Take(GlitchDeals.MaxTry).ToList();
        return answer with { PageCodes = pageOk, CopiedCodes = copiedOk, TryCodes = tryThese };
    }

    /// <summary>The most of the page's own codes among the five tried.</summary>
    internal const int MostPageCodesTried = 3;

    /// <summary>Under "Checkout at ...": how many codes there are to try, or that none are known.</summary>
    internal static string CheckoutDetail(PriceAnswer answer)
        => (answer.TryCodes?.Count ?? 0) switch
        {
            0 when answer.StoreCodesPending == true => "Looking for codes for this store...",
            0 => "No codes known for this store yet.",
            1 => "1 code to try.",
            int n => $"{n} codes to try.",
        };

    private bool _dealsStarting, _dealsStartFailed;
    private DealsStatus? _dealsStatus;

    /// <summary>
    /// Start Glitch Deals: runs its starter and waits for it to answer, then looks the page in
    /// front up as if it had just loaded. The person's click only.
    /// </summary>
    private async Task StartDealsAsync()
    {
        if (_session is not { } session || _dealsStarting)
            return;
        _dealsStarting = true;
        _dealsStartFailed = false;
        RefreshPricePanel();
        bool up = false;
        try
        {
            up = await Task.Run(() => session.Deals.StartAsync());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: starting Glitch Deals failed: {ex.GetType().Name}");
        }
        finally
        {
            _dealsStarting = false;
        }
        if (_closing || IsDisposed)
            return;
        _dealsStartFailed = !up;
        if (up)
        {
            _ = RefreshDealsStatusAsync();
            if (Tabs?.ActiveTab is { } tab && _prices.TryGetValue(tab, out var state) && Current(state)
                && state is { Read: true, Answer: null, Comparing: false } && (state.Product is not null || state.Checkout))
                _ = LookUpAgainAsync(state);
            else if (Tabs?.ActiveTab is { } shown && !_prices.ContainsKey(shown) && Readable(shown))
                OnPriceTabShown(shown);
        }
        RefreshPricePanel();
    }

    /// <summary>Reads what Glitch Deals is doing for the panel's status line, when the panel opens.</summary>
    private async Task RefreshDealsStatusAsync()
    {
        if (_session is not { } session)
            return;
        int asked = ++_dealsStatusAsked;
        try
        {
            var status = await Task.Run(() => session.Deals.StatusAsync());
            // Only the latest read: two can be under way, and the older may answer last.
            if (_closing || IsDisposed || asked != _dealsStatusAsked)
                return;
            _dealsStatus = status;
            RefreshPricePanel();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: what Glitch Deals is doing could not be read: {ex.GetType().Name}");
        }
    }

    private int _dealsStatusAsked;

    /// <summary>Puts the panel back in step with the tab in front, if it is up.</summary>
    private void RefreshPricePanel()
    {
        if (_session is null || _pricePanel is not { Visible: true } panel)
            return;
        var active = Tabs?.ActiveTab;
        PriceState? state = active is not null && _prices.TryGetValue(active, out var known) && SamePage(known.Url, active.Url) ? known : null;
        panel.SetView(ViewOf(state, () => _session?.Deals.Running ?? false));
    }

    private void TogglePricePanel()
    {
        if (_session is null)
            return;
        _pricePanel ??= new PriceFlyout(
            compare: () =>
            {
                // Only for the page in front now: a click just as the tab moves on must not
                // send the page before's name out.
                if (Tabs?.ActiveTab is { } tab && _prices.TryGetValue(tab, out var state) && Current(state))
                    _ = ComparePricesAsync(state);
            },
            openSearch: query =>
            {
                // On an Amazon page, its ASIN too, so the full search shows Amazon's price history.
                string? asin = null, amazon = null;
                if (Tabs?.ActiveTab is { } shown && _prices.TryGetValue(shown, out var known) && Current(known)
                    && GlitchDeals.AmazonDomainOf(known.Url) is { } domain)
                {
                    asin = known.Product?.Sku;
                    amazon = domain;
                }
                if (_session?.Deals.FullSearchUrl(query, run: true, asin, amazon) is { } url && Tabs is { } tabs)
                    _ = tabs.CreateTabAsync(url, profile: tabs.ActiveTab?.Profile ?? "");
            },
            openOffer: url =>
            {
                if (Tabs is { } tabs)
                    _ = tabs.CreateTabAsync(url, profile: tabs.ActiveTab?.Profile ?? "");
            },
            start: () => _ = StartDealsAsync(),
            tryCodes: () =>
            {
                if (Tabs?.ActiveTab is { } tab && _prices.TryGetValue(tab, out var state) && Current(state))
                    _ = TryCodesAsync(state);
            },
            applyCode: code =>
            {
                if (Tabs?.ActiveTab is { } tab && _prices.TryGetValue(tab, out var state) && Current(state))
                    _ = ApplyOneCodeAsync(state, code);
            },
            copyCode: code =>
            {
                try
                {
                    Clipboard.SetText(code);
                    if (Tabs?.ActiveTab is { } tab && _prices.TryGetValue(tab, out var state) && Current(state))
                        Shopping.CopiedCodes.Note(tab.Profile, state.Url, code);
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    Gergur.Diagnostics.DebugLog.WriteAlways($"price check: a code could not be copied: {ex.GetType().Name}");
                }
            },
            noteAccount: () => NoteSignupAccount());
        if (_pricePanel.Visible)
        {
            _pricePanel.Dismiss();
            return;
        }
        if (_pricePanel.JustDismissed)
            return;
        _mainMenu?.Dismiss();
        _downloadsPanel?.Dismiss();
        _historyPanel?.Dismiss();
        _mediaPanel?.Dismiss();
        _agentsPanel?.Dismiss();
        _phonePanel?.Dismiss();
        _songPanel?.Dismiss();
        var active = Tabs?.ActiveTab;
        PriceState? state = active is not null && _prices.TryGetValue(active, out var known) && SamePage(known.Url, active.Url) ? known : null;
        _dealsStartFailed = false;
        _pricePanel.SetView(ViewOf(state, () => _session.Deals.Running));
        _pricePanel.ShowFromButton(this, _priceButton);
        _ = RefreshDealsStatusAsync();
        // Glitch Deals may have started since the page was read: ask again.
        // A page with no product (a cart, a checkout) is read again for its codes and code box as
        // the panel opens: stores draw them seconds after the page loads (Newegg's cart, found
        // 2026-11-16: the codes were not there yet when the page was read).
        if (state is { Read: true, Product: null, Trying: false, Rereading: false })
            _ = LookForCheckoutAsync(state);
        else if (state is { Read: true, Answer: null, Comparing: false } && state.Product is not null)
            _ = LookUpAgainAsync(state);
        else if (state is null && active is not null && Readable(active))
            OnPriceTabShown(active);
    }

    /// <summary>
    /// A page read with no product, looked at again as the panel opens: a checkout's code box and
    /// the codes it prints often appear late (behind "Add a discount code", drawn by the store's
    /// script after the load). Its texts are taken afresh; Glitch Deals is asked again when the
    /// page has just turned out to be a checkout, or had no answer yet.
    /// </summary>
    private async Task LookForCheckoutAsync(PriceState state)
    {
        state.Rereading = true;
        try
        {
            var texts = Shopping.Checkout.ParseTexts(await state.Tab.HearAsync(Shopping.Checkout.TextsScript, TimeSpan.FromSeconds(3)));
            if (!Current(state) || state.Product is not null || state.Trying)
                return;
            var box = Shopping.Checkout.ParseLook(await state.Tab.HearAsync(Shopping.Checkout.LookScript, TimeSpan.FromSeconds(3)));
            if (!Current(state) || state.Product is not null || state.Trying)
                return;
            bool was = state.Checkout;
            state.Texts = Fresher(state.Texts, texts);
            if (box is { Box: true })
                state.Box = box;
            state.Checkout = was || box is { Box: true } || state.Texts.Codes.Count > 0;
            ShowPrice(state);
            if (state.Checkout && (!was || state.Answer is null))
                await LookUpAgainAsync(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: looking for a checkout failed: {ex.GetType().Name}");
        }
        finally
        {
            state.Rereading = false;
        }
    }

    /// <summary>
    /// A page's texts read again: each list the new read found replaces the old, and one it found
    /// empty keeps what was known, since a store part way through redrawing shows less, not none.
    /// </summary>
    internal static PageTexts Fresher(PageTexts known, PageTexts now)
        => new(now.Coupons.Count > 0 ? now.Coupons : known.Coupons, now.Signups.Count > 0 ? now.Signups : known.Signups)
        {
            Codes = now.Codes.Count > 0 ? now.Codes : known.Codes,
        };

    /// <summary>The product already read, looked up again (Glitch Deals started since).</summary>
    private async Task LookUpAgainAsync(PriceState state)
    {
        if (_session is null || state.Product is null && !state.Checkout || !Current(state))
            return;
        var answer = await LookUpAsync(state, compare: false);
        if (!Current(state) || state.Comparing)
            return;
        // A failed ask keeps what was known (after Try codes or a noted account).
        if (answer is null && state.Answer is not null)
            return;
        state.Answer = answer;
        state.Unanswered = answer is null;
        ShowPrice(state);
        await FollowAmazonHistoryAsync(state);
    }
}
