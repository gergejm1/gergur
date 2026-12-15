using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gergur.Diagnostics;

namespace Gergur.Shopping;

/// <summary>
/// A price, its store and when, as the service answers them. Prices are decimals with an ISO
/// currency. <see cref="Quantity"/> is the amount the page sells ("9 oz"), and
/// <see cref="UnitPrice"/> the price of one <see cref="UnitLabel"/> ("oz", "fl oz", "count").
/// </summary>
public sealed record PricePoint(string? Store, decimal? Price, string? Currency)
{
    public string? Quantity { get; init; }
    public decimal? UnitPrice { get; init; }
    public string? UnitLabel { get; init; }
}

/// <summary>
/// One store's offer for the product. <see cref="ComparePrice"/> is its price scaled to the
/// page's amount: null when the sizes cannot be compared, the price itself when the page names
/// no size. <see cref="Direct"/> false: its link opens Google's list of stores for the product,
/// not the store's own page.
/// </summary>
public sealed record PriceOffer(string? Store, decimal? Price, string? Currency, string? Url, string? Condition, bool? InStock, string? CheckedAt)
{
    public bool? Direct { get; init; }
    public string? Quantity { get; init; }
    public decimal? UnitPrice { get; init; }
    public string? UnitLabel { get; init; }
    public decimal? ComparePrice { get; init; }

    /// <summary>Who sells it, on a marketplace, as the store's page says.</summary>
    public string? Seller { get; init; }

    /// <summary>New, used, refurbished or damaged, as the store's own page says.</summary>
    public string? PageCondition { get; init; }

    /// <summary>The store's own shipping charge, when Google gave none.</summary>
    public decimal? Shipping { get; init; }

    /// <summary>The day the sale price ends (YYYY-MM-DD), only within a month.</summary>
    public string? SaleEnds { get; init; }

    /// <summary>The page asks for a quote or a call: Google's price is not one to pay.</summary>
    public bool? QuoteOnly { get; init; }

    /// <summary>The store shows its price only in the cart.</summary>
    public bool? PriceInCart { get; init; }

    /// <summary>Google's price, when the store's page now shows another (then <see cref="PriceOffer.Price"/>).</summary>
    public decimal? GooglePrice { get; init; }

    /// <summary>The page's price is far from Google's (another size or version): neither is trusted.</summary>
    public bool? PriceMismatch { get; init; }

    /// <summary>Not a price to buy at now: a quote, in the cart only, a mismatch, or out of stock.</summary>
    public bool Doubtful => QuoteOnly == true || PriceInCart == true || PriceMismatch == true || InStock == false;
}

/// <summary>
/// A coupon the page itself shows ("Save $15.00 with coupon"), as Glitch Deals read the text
/// Gergur sent. <see cref="Conditional"/>: it has terms (a minimum, two items, a card), so no
/// price after it is worked out. <see cref="Kind"/> is coupon or subscribe.
/// </summary>
public sealed record PageCoupon(string? Text, string? Kind, decimal? AmountOff, double? PercentOff, bool? Conditional, decimal? PriceAfter);

/// <summary>A code posted on Slickdeals for the store, with the post it came from. None is checked.</summary>
public sealed record PostedCode(string? Code, string? Post, string? Url, string? Posted, bool? ForThisProduct);

/// <summary>Codes posted for the store the page is on, newest first.</summary>
public sealed record StoreCodes(string? Store, string? Source, IReadOnlyList<PostedCode>? Codes);

/// <summary>A code the person entered at this store's checkout before, kept on this computer only.</summary>
public sealed record YourCode(string? Code, string? First, string? Last, int? Uses, bool? Worked);

/// <summary>Which of the person's own accounts was used for this store's first-order discount, kept on this computer only.</summary>
public sealed record YourSignup(string? Account, string? First, string? Last, int? Uses, string? Code, bool? Worked);

/// <summary>A page about the product elsewhere, for the person to open (the service never fetches it).</summary>
public sealed record PriceLink(string? Name, string? Label, string? Url);

/// <summary>A price the page showed before.</summary>
public sealed record PriceSeen(string? At, decimal? Price, string? Store);

/// <summary>What the service matched the page to.</summary>
public sealed record PriceProduct(string? Name, string? MatchedBy, string? Confidence);

/// <summary>The typical price, for <see cref="ForSize"/> when the service compared per unit and scaled to the page's amount.</summary>
public sealed record PriceTypical(decimal? Price, int? Count)
{
    public string? ForSize { get; init; }
}

public sealed record PriceLowest(decimal? Price, string? At);

/// <summary>
/// A cheaper store. <see cref="Price"/> is its shelf price, <see cref="ComparePrice"/> its price
/// for the page's amount, and <see cref="Saves"/> the page's price less that. <see cref="Scaled"/>:
/// the sizes differ, and the comparison was made per unit and scaled to the page's amount.
/// </summary>
public sealed record PriceCheaper(string? Store, decimal? Price, string? Url, decimal? Saves)
{
    public decimal? ComparePrice { get; init; }
    public bool? Scaled { get; init; }
}

/// <summary>
/// Whether the page's price is good. <paramref name="Comparable"/> false means the label must
/// not be shown: another currency, or a match that is probably another model.
/// </summary>
public sealed record PriceVerdict(string? Label, double? VsTypicalPct, bool Comparable, bool AtLowestSeen, PriceCheaper? CheaperAt)
{
    /// <summary>What the label was judged on: "stores", "amazonHistory", or null.</summary>
    public string? Basis { get; init; }

    /// <summary>How the page's price stands against Amazon's own average, in percent (-24.8 is under it).</summary>
    public double? VsAmazonAveragePct { get; init; }

    /// <summary>Within a few percent of the lowest Amazon has ever charged.</summary>
    public bool? NearAmazonLow { get; init; }
}

/// <summary>A price and the day it was, from Amazon's price history.</summary>
public sealed record AmazonPricePoint(decimal? Price, string? Date);

/// <summary>One line of Amazon's price history: sold by Amazon, or new or used from other sellers.</summary>
public sealed record AmazonHistoryRow(string? Type, string? Label, AmazonPricePoint? Lowest, AmazonPricePoint? Highest, AmazonPricePoint? Current, decimal? Average);

/// <summary>
/// Amazon's price history for the product, as Glitch Deals fetched it from camelcamelcamel on
/// Compare prices (never on a plain lookup). Its chart image is not shown: loading it would
/// tell camelcamelcamel's chart server which product the person is looking at each time the
/// panel opens; the full search page shows it.
/// </summary>
public sealed record AmazonHistory(string? Source, string? Url, string? Currency, IReadOnlyList<AmazonHistoryRow>? Rows);

/// <summary>
/// Where the page's price sits in Amazon's own price history, for the panel's range bar: the
/// lowest and highest Amazon has charged, its average, and today's price between them
/// (<paramref name="Position"/>, 0 at the lowest, 1 at the highest). Glitch Deals fetches it
/// from camelcamelcamel by the ASIN on a plain lookup of an Amazon page, once per product every
/// 12 hours (asked for 2026-11-15). Its page and chart image are not read: the chart would be
/// loaded from camelcamelcamel's server each time the panel opened.
/// </summary>
public sealed record AmazonRange(
    string? Label, AmazonPricePoint? Lowest, decimal? Average, AmazonPricePoint? Highest,
    decimal? Current, double? Position, double? VsAveragePct, bool? AtLowest);

/// <summary>What Glitch Deals says it is doing (GET /status): its background checks, and Google searches used of the month's.</summary>
public sealed record DealsStatus(bool? Background, int? Used, int? Budget);

/// <summary>
/// The answer to a lookup (the contract is glitchdeals' README, "serve"). Status is ok,
/// pending (a comparison under way: ask again), busy (too many queued: ask again shortly) or
/// unknown.
/// </summary>
public sealed record PriceAnswer(
    string Status,
    PriceProduct? Product,
    PricePoint? Current,
    IReadOnlyList<PriceOffer>? Offers,
    PriceTypical? Typical,
    IReadOnlyList<PriceSeen>? History,
    PriceLowest? Lowest,
    PriceVerdict? Verdict,
    string? ComparedAt,
    IReadOnlyList<string>? Notes)
{
    /// <summary>Pages about the product elsewhere (on Amazon, its price history at camelcamelcamel).</summary>
    public IReadOnlyList<PriceLink>? Links { get; init; }

    /// <summary>Amazon's price history, on an Amazon page once compared; null otherwise.</summary>
    public AmazonHistory? AmazonHistory { get; init; }

    /// <summary>Amazon's price range for the product, on an Amazon page once Glitch Deals has it; null otherwise.</summary>
    public AmazonRange? AmazonRange { get; init; }

    /// <summary>Glitch Deals is fetching Amazon's history for this product: ask again in about a second.</summary>
    public bool? AmazonHistoryPending { get; init; }

    /// <summary>Coupons the page shows, read from its texts.</summary>
    public IReadOnlyList<PageCoupon>? PageCoupons { get; init; }

    /// <summary>The lowest price after a page coupon that needs no subscription and has no terms.</summary>
    public decimal? PriceAfterCoupon { get; init; }

    /// <summary>Codes posted on Slickdeals for this store, or null.</summary>
    public StoreCodes? StoreCodes { get; init; }

    /// <summary>Glitch Deals is reading the store's posted codes: ask again shortly.</summary>
    public bool? StoreCodesPending { get; init; }

    /// <summary>Codes the person entered at this store before.</summary>
    public IReadOnlyList<YourCode>? YourCodes { get; init; }

    /// <summary>At most five codes for Try codes, best bets first, none that failed for the person.</summary>
    public IReadOnlyList<string>? TryCodes { get; init; }

    /// <summary>Gergur's own, never the service's: codes the page prints (<see cref="MainForm.WithLocalCodes"/>).</summary>
    public IReadOnlyList<string>? PageCodes { get; init; }

    /// <summary>Gergur's own, never the service's: codes the person copied from the panel for this store lately.</summary>
    public IReadOnlyList<string>? CopiedCodes { get; init; }

    /// <summary>An answer with nothing in it, for local codes when the service gave none.</summary>
    public static PriceAnswer Empty { get; } = new("ok", null, null, null, null, null, null, null, null, null);

    /// <summary>The page's texts that read as a first-order or signup discount.</summary>
    public IReadOnlyList<string>? SignupOffers { get; init; }

    /// <summary>The person's accounts used for this store's welcome discount, most recent first.</summary>
    public IReadOnlyList<YourSignup>? YourSignups { get; init; }

    public bool Pending => Status is "pending" or "busy";

    /// <summary>Worth a dot on the button: a good price, or the lowest this page has shown.</summary>
    public bool WorthADot => Verdict is { Comparable: true, Label: "good" } || Verdict is { AtLowestSeen: true } && (History?.Count ?? 0) >= 2;
}

/// <summary>
/// Gergur's side of Glitch Deals, the person's own price tracker (a separate Python program,
/// <c>python -m glitchdeals serve</c>): it keeps each product page's price history and, on a
/// click, compares the price with other stores. Found through files it writes while it runs:
/// <c>%LOCALAPPDATA%\GlitchDeals\port.txt</c> (there only while it listens) and
/// <c>token.txt</c>, sent as <c>X-GlitchDeals-Token</c>. It listens on 127.0.0.1 only and
/// is asked directly, never through the vpn and never from a page: a page fetching it would
/// hand every site a way in, and would be refused anyway (mixed content, local network access).
/// </summary>
public sealed class GlitchDeals : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>How long one call may take. A comparison is started and polled, never waited on.</summary>
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(8);

    /// <summary>The most of an answer that is read.</summary>
    internal const int MaxAnswer = 1_000_000;

    private readonly string _dir;
    private readonly HttpClient _http;

    /// <summary>
    /// Where its files are looked for: %LOCALAPPDATA%\GlitchDeals, except in a test instance
    /// (both <c>GERGUR_DATA_DIR</c> and <c>GERGUR_TEST_GLITCHDEALS_DIR</c> set), where a stand-in
    /// takes its place so the price check can be run without the person's own price history.
    /// </summary>
    internal static string? FolderFrom(string? dataDir, string? testDir)
        => !string.IsNullOrWhiteSpace(dataDir) && !string.IsNullOrWhiteSpace(testDir) && Path.IsPathFullyQualified(testDir.Trim())
            ? testDir.Trim()
            : null;

    /// <summary>The one the browser uses: <see cref="FolderFrom"/> with this process's environment.</summary>
    public static GlitchDeals ForThisInstance() => new(FolderFrom(
        Environment.GetEnvironmentVariable("GERGUR_DATA_DIR"),
        Environment.GetEnvironmentVariable("GERGUR_TEST_GLITCHDEALS_DIR")));

    /// <param name="dir">Where its port and token files are. Defaults to %LOCALAPPDATA%\GlitchDeals; a test passes its own.</param>
    /// <param name="handler">For tests: answers the requests instead of the service.</param>
    /// <param name="listening">Whether something listens on a loopback port; a test passes its own.</param>
    public GlitchDeals(string? dir = null, HttpMessageHandler? handler = null, Func<int, bool>? listening = null)
    {
        _dir = dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlitchDeals");
        _listening = listening ?? ListeningOnLoopback;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = CallBudget }
            : new HttpClient(handler) { Timeout = CallBudget };
        _http.MaxResponseContentBufferSize = MaxAnswer;
    }

    /// <summary>
    /// Where the service is listening and its token, or null when it is not running (no port
    /// file) or its files are not what it writes: a port from 1024 to 65535, a token of 16 to
    /// 256 printable characters with no spaces.
    /// </summary>
    internal (int Port, string Token)? Find()
    {
        try
        {
            string portFile = Path.Combine(_dir, "port.txt"), tokenFile = Path.Combine(_dir, "token.txt");
            if (!File.Exists(portFile) || !File.Exists(tokenFile))
                return null;
            if (!int.TryParse(File.ReadAllText(portFile).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1024 or > 65535)
                return null;
            string token = File.ReadAllText(tokenFile).Trim();
            if (token.Length is < 16 or > 256 || !token.All(c => c is > ' ' and < '\x7f'))
                return null;
            return (port, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Whether it was running when last looked, and when: the panel asks on the window's
    // thread, as often as the chrome changes, and its files need not be read every time.
    private long _runningCheckedTicks;
    private bool _runningWas;

    /// <summary>How long whether it is running is taken as known.</summary>
    internal static readonly TimeSpan RunningKnownFor = TimeSpan.FromSeconds(2);

    private readonly Func<int, bool> _listening;
    private static int _tableUnreadableLogged;

    /// <summary>
    /// Whether something listens on <paramref name="port"/> on this computer, from the system's
    /// own table (no connection made, so nothing waits on the window's thread). Unknown counts as
    /// listening, so a table that cannot be read never hides a running service.
    /// </summary>
    internal static bool ListeningOnLoopback(int port)
    {
        try
        {
            // What every call dials is 127.0.0.1, so only a listener that reaches: IPv4 loopback,
            // IPv4 any, or IPv6 any (dual stack). One on ::1 alone or on another address is not it.
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(at => at.Port == port && (at.Address.Equals(System.Net.IPAddress.IPv6Any)
                    || at.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        && (System.Net.IPAddress.IsLoopback(at.Address) || at.Address.Equals(System.Net.IPAddress.Any))));
        }
        catch (Exception ex)
        {
            // Asked on the window's thread, in an app with no unhandled exception handler.
            if (Interlocked.Exchange(ref _tableUnreadableLogged, 1) == 0)
                DebugLog.WriteAlways($"price check: the listening ports could not be read ({ex.GetType().Name}); Glitch Deals is taken as running when its files are there");
            return true;
        }
    }

    /// <summary>
    /// Whether it looks to be running now (looked at most every <see cref="RunningKnownFor"/>):
    /// its files are there and something listens on its port. The files alone outlive a crash or
    /// a reboot, and the panel then never offered Start (the person's, 2026-11-18).
    /// </summary>
    public bool Running
    {
        get
        {
            long now = Environment.TickCount64, checkedAt = Interlocked.Read(ref _runningCheckedTicks);
            if (checkedAt != 0 && now - checkedAt < RunningKnownFor.TotalMilliseconds)
                return _runningWas;
            _runningWas = Find() is { } at && _listening(at.Port);
            Interlocked.Exchange(ref _runningCheckedTicks, now);
            return _runningWas;
        }
    }

    /// <summary>
    /// Glitch Deals' own starter, which it writes beside its token each time it starts:
    /// a script that starts it with no window unless it is already running (safe to run any
    /// number of times; a second copy cannot bind its port). Not there until it has run once.
    /// </summary>
    internal string StartScript => Path.Combine(_dir, "start.vbs");

    /// <summary>Whether Start Glitch Deals can do anything: its starter is there.</summary>
    public bool CanStart => File.Exists(StartScript);

    /// <summary>How long a start is waited for before it is said not to have worked; measured at about 3 s.</summary>
    internal static readonly TimeSpan StartWait = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Starts Glitch Deals, the person's click only: runs its starter through Windows Script
    /// Host with no window (<c>wscript //B //NoLogo start.vbs</c>), then waits for it to answer
    /// /health, at most <see cref="StartWait"/>. True once it answers. Gergur never writes the
    /// starter and runs it only from Glitch Deals' own folder.
    /// </summary>
    /// <param name="wait">How long it is waited for; null is <see cref="StartWait"/>, a test passes less.</param>
    public async Task<bool> StartAsync(CancellationToken stop = default, TimeSpan? wait = null)
    {
        try
        {
            return await StartCoreAsync(stop, wait ?? StartWait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> StartCoreAsync(CancellationToken stop, TimeSpan wait)
    {
        if (await HealthyAsync(stop).ConfigureAwait(false))
        {
            Interlocked.Exchange(ref _runningCheckedTicks, 0);
            return true;
        }
        string script = StartScript;
        if (!File.Exists(script))
            return false;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wscript.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _dir,
            };
            start.ArgumentList.Add("//B");
            start.ArgumentList.Add("//NoLogo");
            start.ArgumentList.Add(script);
            using var _ = System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            DebugLog.WriteAlways($"price check: Glitch Deals could not be started: {ex.GetType().Name}");
            return false;
        }
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < wait)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), stop).ConfigureAwait(false);
            if (await HealthyAsync(stop).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _runningCheckedTicks, 0);
                return true;
            }
        }
        DebugLog.WriteAlways($"price check: Glitch Deals was started and did not answer within {wait.TotalSeconds:0} s");
        return false;
    }

    /// <summary>Whether it answers /health now (its port file can outlive a crash).</summary>
    internal async Task<bool> HealthyAsync(CancellationToken stop = default)
    {
        if (Find() is not { } at)
            return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{at.Port}/health");
            request.Headers.Add("X-GlitchDeals-Token", at.Token);
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(stop);
            quick.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await _http.SendAsync(request, quick.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// What it is doing in the background (GET /status): whether its background checks run and
    /// how many of the month's Google searches are used. Null when it does not answer usefully.
    /// </summary>
    public async Task<DealsStatus?> StatusAsync(CancellationToken stop = default)
    {
        if (Find() is not { } at)
            return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{at.Port}/status");
            request.Headers.Add("X-GlitchDeals-Token", at.Token);
            using var response = await _http.SendAsync(request, stop).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return ParseStatus(await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>The parts of /status the panel shows; null when it is not an answer.</summary>
    internal static DealsStatus? ParseStatus(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            static int? Count(JsonElement e, string name)
                => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                   && v.TryGetInt32(out int n) && n is >= 0 and < 10_000_000 ? n : null;
            var usage = root.TryGetProperty("usage", out var u) ? u : default;
            bool? background = root.TryGetProperty("background", out var b) && b.ValueKind == JsonValueKind.Object
                && b.TryGetProperty("running", out var r) && r.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? r.GetBoolean()
                    : null;
            return new DealsStatus(background, Count(usage, "used"), Count(usage, "budget"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Looks the page up: records its price in the history and answers what is known. With
    /// <paramref name="compare"/> it also starts a comparison with other stores (the person's
    /// click only: that is what sends the product's name out, to the services the
    /// glitchdeals README lists), answered as pending until it is done.
    /// Null when the service is not running or did not answer usefully.
    /// </summary>
    public Task<PriceAnswer?> LookupAsync(string url, ProductInfo product, string site, bool compare, CancellationToken stop = default)
        => LookupAsync(url, product, site, compare, PageTexts.None, stop);

    /// <summary>
    /// The lookup, with the page's coupon and welcome-offer texts (<paramref name="texts"/>),
    /// which Glitch Deals reads into coupons and welcome offers. <paramref name="product"/>
    /// null: a checkout page, looked up by its address alone for the store's codes; never compared.
    /// </summary>
    public async Task<PriceAnswer?> LookupAsync(string url, ProductInfo? product, string site, bool compare, PageTexts texts, CancellationToken stop = default)
    {
        if (Find() is not { } at)
            return null;
        var body = new Dictionary<string, object?>
        {
            ["url"] = ForService(url),
            ["site"] = site,
        };
        if (product is not null)
            body["title"] = product.Name;
        if (texts.Coupons.Count > 0)
            body["pageCoupons"] = texts.Coupons.Take(PageTexts.Most).ToArray();
        if (texts.Signups.Count > 0)
            body["pageSignups"] = texts.Signups.Take(PageTexts.Most).ToArray();
        if (product?.Price is { } price)
            body["price"] = price;
        if (product?.Currency is { } currency)
            body["currency"] = currency;
        if (product?.Gtin is { } gtin)
            body["gtin"] = gtin;
        if (product?.Sku is { } sku)
            body["sku"] = sku;
        if (compare && product is not null)
            body["compare"] = true;
        try
        {
            // With its length, never chunked: JsonContent streams with no Content-Length, which a
            // plain Python server reads as an empty body (found live, against a stand-in).
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{at.Port}/lookup")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-GlitchDeals-Token", at.Token);
            using var response = await _http.SendAsync(request, stop).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogOnce($"price check: Glitch Deals answered {(int)response.StatusCode}");
                return null;
            }
            string text = await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
            LogOnce(null);
            return Parse(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (!stop.IsCancellationRequested)
                LogOnce($"price check: Glitch Deals did not answer: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Notes a code entered at the store's checkout (POST /codes), and whether the store took it
    /// (null when not known). Kept in Glitch Deals' my_codes.json on this computer; nothing is
    /// sent anywhere else. False when it was not recorded.
    /// </summary>
    public Task<bool> RecordCodeAsync(string url, string code, bool? worked, CancellationToken stop = default)
        => CleanCode(code) is { } clean
            ? PostAsync("/codes", new Dictionary<string, object?> { ["url"] = ForService(url), ["code"] = clean, ["worked"] = worked }, stop)
            : Task.FromResult(false);

    /// <summary>
    /// Notes that one of the person's own accounts was used for the store's first-order or
    /// signup discount (POST /signups). Kept in Glitch Deals' signups.json on this computer.
    /// </summary>
    public Task<bool> RecordSignupAsync(string url, string account, bool? worked, CancellationToken stop = default)
    {
        string clean = ProductPage.Line(account, MaxAccount);
        return clean.Length == 0
            ? Task.FromResult(false)
            : PostAsync("/signups", new Dictionary<string, object?> { ["url"] = ForService(url), ["account"] = clean, ["worked"] = worked }, stop);
    }

    /// <summary>The longest account name Glitch Deals keeps.</summary>
    internal const int MaxAccount = 120;

    private async Task<bool> PostAsync(string path, Dictionary<string, object?> body, CancellationToken stop)
    {
        if (Find() is not { } at)
            return false;
        if (body.TryGetValue("worked", out var worked) && worked is null)
            body.Remove("worked");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{at.Port}{path}")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-GlitchDeals-Token", at.Token);
            using var response = await _http.SendAsync(request, stop).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                LogOnce($"price check: Glitch Deals answered {(int)response.StatusCode} to {path}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (!stop.IsCancellationRequested)
                LogOnce($"price check: Glitch Deals did not answer {path}: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// A code as stores print them, upper case with no spaces, 3 to 30 letters, digits, - or _
    /// (Glitch Deals' own rule); else null. Only such a code is ever typed into a page.
    /// </summary>
    internal static string? CleanCode(string? code)
    {
        string clean = new string((code ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        return clean.Length is >= 3 and <= 30 && clean.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? clean : null;
    }

    // The last trouble logged: a port file left by a crashed service fails every page and
    // every poll alike, and is written down once until something changes.
    private string? _lastLogged;

    private void LogOnce(string? line)
    {
        if (Interlocked.Exchange(ref _lastLogged, line) != line && line is not null)
            DebugLog.WriteAlways(line);
    }

    /// <summary>The most of one name, store or condition the service sends that is shown.</summary>
    internal const int MaxShown = 200;

    private static string? Shown(string? text) => text is null ? null : ProductPage.Line(text, MaxShown);

    /// <summary>The most codes kept of any one list.</summary>
    internal const int MaxCodes = 20;

    /// <summary>The most codes Try codes types in, as Glitch Deals sends them.</summary>
    internal const int MaxTry = 5;

    /// <summary>The most links shown.</summary>
    internal const int MaxLinks = 3;

    /// <summary>An amount or a unit as the service names it ("9 oz", "fl oz"), short; else none.</summary>
    private static string? Amount(string? text)
        => text is null ? null : ProductPage.Line(text, 24) is { Length: > 0 } line ? line : null;

    private static decimal? Positive(decimal? value) => value is > 0 and < 10_000_000 ? value : null;

    /// <summary>The kinds of line Amazon's price history has, in the order shown.</summary>
    internal static readonly string[] AmazonHistoryTypes = ["amazon", "new", "used"];

    /// <summary>
    /// Amazon's price history cleaned: its page only when it is camelcamelcamel's over https, its
    /// currency a code, one line per known kind at most, prices positive, dates short. Null when
    /// nothing in it is usable.
    /// </summary>
    private static AmazonHistory? CleanHistory(AmazonHistory? history)
    {
        if (history is null)
            return null;
        static AmazonPricePoint? Point(AmazonPricePoint? p)
            => p is { } point && Positive(point.Price) is { } price ? new AmazonPricePoint(price, point.Date is null ? null : ProductPage.Line(point.Date, 40)) : null;
        var rows = (history.Rows ?? [])
            .Where(r => r is not null && AmazonHistoryTypes.Contains(r.Type))
            .GroupBy(r => r.Type).Select(g => g.First())
            .OrderBy(r => Array.IndexOf(AmazonHistoryTypes, r.Type))
            .Select(r => new AmazonHistoryRow(r.Type, Shown(r.Label), Point(r.Lowest), Point(r.Highest), Point(r.Current), Positive(r.Average)))
            .Where(r => r.Lowest is not null || r.Highest is not null || r.Average is not null)
            .ToList();
        if (rows.Count == 0)
            return null;
        string? url = OfferUrl(history.Url) is { } page && Uri.TryCreate(page, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && (uri.Host == "camelcamelcamel.com" || uri.Host.EndsWith(".camelcamelcamel.com", StringComparison.Ordinal))
                ? page
                : null;
        return new AmazonHistory("camelcamelcamel", url, ProductPage.CurrencyOf(history.Currency), rows);
    }

    /// <summary>
    /// Amazon's price range cleaned: a positive lowest and highest, the lowest not above the
    /// highest, the average between them or none, the position cut to 0..1, dates and the label
    /// short. Null when there is no range to draw.
    /// </summary>
    /// <summary>The most a price can be over or under its average, in percent, and still be believed.</summary>
    internal const double MaxPercent = 1000;

    internal static AmazonRange? CleanRange(AmazonRange? range)
    {
        if (range is null || Positive(range.Lowest?.Price) is not { } low || Positive(range.Highest?.Price) is not { } high || high < low)
            return null;
        static string? Date(string? date) => date is null ? null : ProductPage.Line(date, 40);
        decimal? average = Positive(range.Average) is { } a && a >= low && a <= high ? a : null;
        double? position = range.Position is { } p && double.IsFinite(p) ? Math.Clamp(p, 0, 1) : null;
        double? vs = range.VsAveragePct is { } v && double.IsFinite(v) && Math.Abs(v) < MaxPercent ? v : null;
        return new AmazonRange(
            Shown(range.Label), new AmazonPricePoint(low, Date(range.Lowest!.Date)), average,
            new AmazonPricePoint(high, Date(range.Highest!.Date)), Positive(range.Current), position, vs, range.AtLowest);
    }

    /// <summary>A store's link as it may be opened and shown: http or https, no longer than <see cref="MaxUrl"/>; else none.</summary>
    internal static string? OfferUrl(string? url)
        => url is { Length: > 0 and <= MaxUrl }
           && Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? url
            : null;

    /// <summary>An answer as the service sends it, or null when it is not one.</summary>
    internal static PriceAnswer? Parse(string text)
    {
        try
        {
            var answer = JsonSerializer.Deserialize<PriceAnswer>(text, Json);
            if (answer is not { Status: "ok" or "pending" or "busy" or "unknown" })
                return null;
            // Names and stores come from Google Shopping and other stores' pages: one printable
            // line each, as the page's own are, before they are drawn or read aloud.
            return answer with
            {
                Product = answer.Product is { } p ? p with { Name = Shown(p.Name) } : null,
                Current = answer.Current is { } c
                    ? c with { Store = Shown(c.Store), Currency = ProductPage.CurrencyOf(c.Currency), Quantity = Amount(c.Quantity), UnitLabel = Amount(c.UnitLabel), UnitPrice = Positive(c.UnitPrice) }
                    : null,
                Offers = answer.Offers?.Where(o => o is not null).Select(o => o with
                {
                    Store = Shown(o.Store),
                    Condition = Shown(o.Condition),
                    Currency = ProductPage.CurrencyOf(o.Currency),
                    Url = OfferUrl(o.Url),
                    Quantity = Amount(o.Quantity),
                    UnitLabel = Amount(o.UnitLabel),
                    UnitPrice = Positive(o.UnitPrice),
                    ComparePrice = Positive(o.ComparePrice),
                    Seller = Shown(o.Seller),
                    PageCondition = Amount(o.PageCondition),
                    Shipping = o.Shipping is >= 0 and < 10_000 ? o.Shipping : null,
                    SaleEnds = o.SaleEnds is { } ends && DateTime.TryParseExact(ends, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? ends : null,
                    GooglePrice = Positive(o.GooglePrice),
                }).ToList(),
                PageCoupons = answer.PageCoupons?.Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Text)).Take(PageTexts.Most)
                    .Select(c => c with
                    {
                        Text = Shown(c.Text),
                        Kind = c.Kind is "coupon" or "subscribe" ? c.Kind : null,
                        AmountOff = Positive(c.AmountOff),
                        PercentOff = c.PercentOff is > 0 and < 100 ? c.PercentOff : null,
                        PriceAfter = Positive(c.PriceAfter),
                    }).ToList(),
                PriceAfterCoupon = Positive(answer.PriceAfterCoupon),
                StoreCodes = answer.StoreCodes is { } posted
                    ? posted with
                    {
                        Store = Shown(posted.Store),
                        Source = Shown(posted.Source),
                        Codes = (posted.Codes ?? []).Where(c => c is not null && CleanCode(c.Code) is not null).Take(MaxCodes)
                            .Select(c => c with { Code = CleanCode(c.Code), Post = Shown(c.Post), Url = OfferUrl(c.Url), Posted = Shown(c.Posted) }).ToList(),
                    }
                    : null,
                YourCodes = answer.YourCodes?.Where(c => c is not null && CleanCode(c.Code) is not null).Take(MaxCodes)
                    .Select(c => c with { Code = CleanCode(c.Code), First = Shown(c.First), Last = Shown(c.Last) }).ToList(),
                TryCodes = answer.TryCodes?.Select(CleanCode).OfType<string>().Distinct().Take(MaxTry).ToList(),
                SignupOffers = answer.SignupOffers?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => Shown(t)!).Distinct().Take(PageTexts.Most).ToList(),
                YourSignups = answer.YourSignups?.Where(a => a is not null && !string.IsNullOrWhiteSpace(a.Account)).Take(MaxCodes)
                    .Select(a => a with { Account = ProductPage.Line(a.Account, MaxAccount), First = Shown(a.First), Last = Shown(a.Last), Code = CleanCode(a.Code) }).ToList(),
                Typical = answer.Typical is { } t ? t with { ForSize = Amount(t.ForSize) } : null,
                Links = answer.Links?.Where(l => l is not null && OfferUrl(l.Url) is not null && !string.IsNullOrWhiteSpace(l.Label))
                    .Select(l => l with { Name = Shown(l.Name), Label = Shown(l.Label) }).Take(MaxLinks).ToList(),
                AmazonHistory = CleanHistory(answer.AmazonHistory),
                AmazonRange = CleanRange(answer.AmazonRange),
                History = answer.History?.Where(h => h is not null).Select(h => h with { Store = Shown(h.Store) }).ToList(),
                Verdict = answer.Verdict is { CheaperAt: { } cheaper } v ? v with { CheaperAt = cheaper with { Store = Shown(cheaper.Store), Price = Positive(cheaper.Price), Saves = Positive(cheaper.Saves), Url = OfferUrl(cheaper.Url), ComparePrice = Positive(cheaper.ComparePrice) } } : answer.Verdict,
                Notes = answer.Notes?.Where(n => n is not null).Select(n => Shown(n)!).ToList(),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The full search page for a product: the service's own page, which takes its token from
    /// the fragment and removes it from the address at once. <paramref name="run"/> searches
    /// straight away (a comparison's worth of the service's searches); without it the box is
    /// only filled in.
    /// </summary>
    public string? FullSearchUrl(string query, bool run, string? asin = null, string? amazon = null)
        => Find() is { } at
            ? $"http://127.0.0.1:{at.Port}/app?q={Uri.EscapeDataString(ProductPage.Line(query, ProductPage.MaxName))}{(run ? "&run=1" : "")}{AmazonPart(asin, amazon)}#token={Uri.EscapeDataString(at.Token)}"
            : null;

    /// <summary>
    /// On an Amazon page, what the full search is told so that it shows Amazon's price history:
    /// the ASIN, and the store's domain when it is not amazon.com. Empty for anything that is
    /// not an ASIN or an Amazon domain.
    /// </summary>
    internal static string AmazonPart(string? asin, string? amazon)
    {
        asin = asin?.ToUpperInvariant();
        if (asin is null || !System.Text.RegularExpressions.Regex.IsMatch(asin, "^[A-Z0-9]{10}\\z"))
            return "";
        string part = "&asin=" + asin;
        if (amazon is not null && amazon != "amazon.com" && amazon.StartsWith("amazon.", StringComparison.Ordinal)
            && AmazonStores.Contains(amazon["amazon.".Length..]))
            part += "&amazon=" + amazon;
        return part;
    }

    /// <summary>
    /// Amazon's own stores, by what follows "amazon." in their domain. The page reader
    /// (<see cref="ProductPage.ReadScript"/>, its currency by store) holds the same list, and a
    /// test holds the two together: amazon.example.com, or any amazon.xyz, is not Amazon.
    /// </summary>
    internal static readonly string[] AmazonStores =
        ["com", "ca", "com.mx", "com.br", "co.uk", "de", "fr", "it", "es", "nl", "ie", "com.be", "se", "pl", "com.tr", "ae", "sa", "in", "co.jp", "com.au", "sg"];

    /// <summary>The Amazon store an address is on ("amazon.co.uk"), or null when it is not one.</summary>
    internal static string? AmazonDomainOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var m = System.Text.RegularExpressions.Regex.Match(uri.Host.ToLowerInvariant(), "(?:^|\\.)amazon\\.([a-z.]+)\\z");
        return m.Success && AmazonStores.Contains(m.Groups[1].Value) ? "amazon." + m.Groups[1].Value : null;
    }

    /// <summary>
    /// An address with the service's token taken out, for anything that keeps addresses (the
    /// history): the full search page's address carries it in its fragment until the page
    /// removes it. Every other address is answered as it is.
    /// </summary>
    public static string WithoutToken(string url)
    {
        // Called for every address a tab takes: the plain check first.
        if (url is null || !url.Contains("token=", StringComparison.OrdinalIgnoreCase))
            return url!;
        int hash = url.IndexOf('#');
        if (hash < 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            return url;
        // Only a value named exactly token: a local app's own #access_token or #id_token is
        // its business, and is left as it is.
        string[] parts = url[(hash + 1)..].Split('&');
        var kept = parts.Where(p => !p.StartsWith("token=", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (kept.Length == parts.Length)
            return url;
        return kept.Length == 0 ? url[..hash] : url[..hash] + "#" + string.Join('&', kept);
    }

    /// <summary>The most of a page's address that is sent: the history keys on it, so it is kept whole up to this.</summary>
    internal const int MaxUrl = 2048;

    /// <summary>
    /// A page's address as the service is told it: without the fragment (an anchor on the
    /// page, sometimes a sign-in or tracking value, never part of which product it is), and
    /// cut to <see cref="MaxUrl"/>. The query stays: shops tell models and sizes apart by it.
    /// </summary>
    internal static string ForService(string url)
    {
        int hash = url.IndexOf('#');
        string page = hash >= 0 ? url[..hash] : url;
        return page.Length > MaxUrl ? page[..MaxUrl] : page;
    }

    public void Dispose() => _http.Dispose();
    // The browser's one (AppSession.Deals) lives as long as the process, as the session does,
    // which has no end of its own to dispose it at; tests dispose theirs.
}

/// <summary>
/// Short texts off the page for Glitch Deals to read: what looks like a coupon ("Save $15.00
/// with coupon") and what looks like a first-order or signup discount ("15% off your first
/// order"), at most <see cref="Most"/> each, one line of at most <see cref="Longest"/>.
/// </summary>
public sealed record PageTexts(IReadOnlyList<string> Coupons, IReadOnlyList<string> Signups)
{
    /// <summary>
    /// Codes the page itself prints ("$70 off w/ promo code BFF36"), cleaned to a store code. Kept
    /// in Gergur: listed and tried with the store's, never sent anywhere by themselves.
    /// </summary>
    public IReadOnlyList<string> Codes { get; init; } = [];

    /// <summary>The most page codes kept.</summary>
    public const int MostCodes = 8;

    public const int Most = 6;
    public const int Longest = 300;

    public static readonly PageTexts None = new([], []);
}
