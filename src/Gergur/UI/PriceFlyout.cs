using System.Globalization;
using Gergur.Shopping;

namespace Gergur.UI;

/// <summary>
/// What the price panel shows. <paramref name="Answer"/> is the service's, when there is one;
/// <paramref name="Headline"/> and <paramref name="Detail"/> say what happened otherwise (not a
/// product page, the service not running).
/// </summary>
/// <param name="CanCompare">A product the service answered for, so Compare prices can be pressed.</param>
/// <param name="Comparing">A comparison is under way.</param>
/// <param name="SearchQuery">What Open Savings page looks for, or null when it cannot be opened.</param>
internal sealed record PriceView(string Headline, string Detail, PriceAnswer? Answer, bool CanCompare, bool Comparing, string? SearchQuery)
{
    /// <summary>Glitch Deals is not running: the first button starts it instead of comparing.</summary>
    public bool ServiceDown { get; init; }

    /// <summary>Its starter is there, so Start Glitch Deals can be pressed.</summary>
    public bool CanStart { get; init; }

    /// <summary>A start is under way.</summary>
    public bool Starting { get; init; }

    /// <summary>The line above the buttons while it runs ("Running in the background. 12 of 250 searches used"), or null.</summary>
    public string? Status { get; init; }

    /// <summary>A checkout, not a product: Try codes in place of Compare prices.</summary>
    public bool Checkout { get; init; }

    /// <summary>The checkout has a code box with its Apply button, and there are codes to try.</summary>
    public bool CanTry { get; init; }

    /// <summary>Try codes is under way.</summary>
    public bool Trying { get; init; }

    /// <summary>What Try codes is doing or found, or null.</summary>
    public string? TryLine { get; init; }

    /// <summary>Try codes found a code that lowered the total.</summary>
    public bool TryGood { get; init; }

    public static readonly PriceView Reading = new("Reading this page...", "", null, false, false, null);

    public static readonly PriceView NotAProduct = new("No product on this page", "Open a product's own page in a shop.", null, false, false, null);

    public static readonly PriceView NotRunning = new("Glitch Deals is not running", "", null, false, false, null) { ServiceDown = true };

    /// <summary>What to say under "not running": how to start it, by the button when it can be.</summary>
    internal static string NotRunningDetail(bool canStart, bool startFailed)
        => startFailed ? "It did not start. Run python -m glitchdeals start in its folder to see why."
            : canStart ? "Press Start Glitch Deals below."
            : "Run python -m glitchdeals start once in the Glitched Deels folder.";

    /// <summary>The one status line of a checkout while Glitch Deals is down, short enough for its row.</summary>
    internal static string CheckoutDownStatus(bool canStart, bool starting, bool startFailed)
        => starting ? "Starting Glitch Deals..."
            : startFailed ? "Did not start. Run python -m glitchdeals start."
            : canStart ? "Glitch Deals is not running."
            : "Run python -m glitchdeals start once to set it up.";

    public static PriceView NoAnswer(string name) => new(name, "Glitch Deals did not answer. Try again in a moment.", null, false, false, name);
}

/// <summary>Icons for the price button, from the system icon font.</summary>
internal static class PriceGlyphs
{
    public const string Tag = "\uE8EC";   // Tag
}

/// <summary>How the price panel writes prices, dates and the verdict.</summary>
internal static class PriceText
{
    /// <summary>A price in its currency: $1,299.00 for dollars, 1,299.00 EUR otherwise.</summary>
    internal static string Money(decimal? price, string? currency)
    {
        if (price is not { } p)
            return "";
        string amount = p.ToString("#,##0.00", CultureInfo.InvariantCulture);
        return currency is null or "USD" ? "$" + amount : amount + " " + currency;
    }

    /// <summary>A day from the service's ISO time, as "Nov 3, 2026"; empty when it is not one.</summary>
    internal static string Day(string? iso)
        => DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture)
            : "";

    /// <summary>
    /// The verdict in words, or empty: only when the service says the price can be compared
    /// (the same currency, a confident match), since otherwise it is probably another model.
    /// </summary>
    internal static string Verdict(PriceVerdict? verdict)
    {
        if (verdict is not { Comparable: true } v)
            return "";
        string label = v.Label switch
        {
            "good" => "Good price",
            "typical" => "Typical price",
            "high" => "High price",
            _ => "",
        };
        if (label.Length == 0)
            return "";
        if (v.VsTypicalPct is { } pct && Math.Abs(pct) >= 1)
            label += $", {Math.Abs(Math.Round(pct)).ToString(CultureInfo.InvariantCulture)}% {(pct < 0 ? "under" : "over")} typical";
        return label;
    }

    /// <summary>The line under the product's name: the page's price and where.</summary>
    internal static string PriceLine(PriceAnswer answer)
        => answer.Current is { Price: not null } current
            ? Money(current.Price, current.Currency) + (string.IsNullOrEmpty(current.Store) ? "" : " at " + current.Store)
            : "";

    /// <summary>"/ oz" for a unit, "/ item" for a count.</summary>
    internal static string PerUnit(string? unit)
        => unit is null or "" ? "" : string.Equals(unit, "count", StringComparison.OrdinalIgnoreCase) ? " / item" : " / " + unit;

    /// <summary>
    /// A price per unit: two decimals from a dollar up, and up to four under one, where two
    /// would make $0.031 and $0.034 one price.
    /// </summary>
    internal static string UnitMoney(decimal unit, string? currency)
    {
        if (unit >= 1)
            return Money(unit, currency);
        string amount = unit.ToString("0.00##", CultureInfo.InvariantCulture);
        return currency is null or "USD" ? "$" + amount : amount + " " + currency;
    }

    /// <summary>" for your 9 oz", or " for the same amount" when the page names no size.</summary>
    private static string ForYours(PricePoint? current)
        => current?.Quantity is { Length: > 0 } amount ? " for your " + amount : " for the same amount";

    /// <summary>
    /// Under the price, when the service knows it per unit: "$1.22 / oz, 9 oz". Empty otherwise.
    /// </summary>
    internal static string UnitLine(PricePoint? current)
    {
        if (current is not { UnitPrice: { } unit })
            return "";
        string line = UnitMoney(unit, current.Currency) + PerUnit(current.UnitLabel);
        return current.Quantity is { Length: > 0 } amount ? line + ", " + amount : line;
    }

    /// <summary>
    /// An offer of another size, scaled to the page's: "3 oz, about $11.91 for your 9 oz".
    /// Empty when the sizes cannot be compared or are the same.
    /// </summary>
    internal static string ScaledLine(PriceOffer offer, PricePoint? current)
    {
        if (offer.ComparePrice is not { } scaled || offer.Price is not { } price || scaled == price)
            return "";
        string theirs = offer.Quantity is { Length: > 0 } size ? size + ", " : "";
        return theirs + "about " + Money(scaled, offer.Currency) + ForYours(current);
    }

    /// <summary>
    /// Where it is cheaper, the saving first so that a long store name is what the row cuts:
    /// "$0.50 less at Shop", or, another size scaled to the page's, "About $0.50 less for the
    /// same amount at Shop" (its shelf price and size are in its offer row). Empty when the
    /// service names nowhere.
    /// </summary>
    internal static string CheaperLine(PriceAnswer answer)
    {
        if (answer.Verdict is not { Comparable: true, CheaperAt: { Saves: > 0 } cheaper })
            return "";
        string saves = Money(cheaper.Saves, answer.Current?.Currency);
        string store = string.IsNullOrEmpty(cheaper.Store) ? "another store" : cheaper.Store;
        return cheaper.Scaled == true ? $"About {saves} less for the same amount at {store}" : $"{saves} less at {store}";
    }

    // camelcamelcamel's own dates ("Feb 13, 2022", "Oct 02, 2026"), and ISO days.
    private static readonly string[] MonthFormats = ["MMM d, yyyy", "MMM dd, yyyy", "yyyy-MM-dd"];

    /// <summary>A month from Amazon's history's dates ("Feb 2022"), or the date as given when it is not one.</summary>
    internal static string Month(string? date)
        => date is null ? "" : DateTime.TryParseExact(date.Trim(), MonthFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at.ToString("MMM yyyy", CultureInfo.InvariantCulture)
            : date;

    /// <summary>The currency of Amazon's history: its own, else the page's. Null when neither is known.</summary>
    internal static string? AmazonCurrency(PriceAnswer answer) => answer.AmazonHistory?.Currency ?? answer.Current?.Currency;

    /// <summary>
    /// Whether Amazon's history is shown at all: only when the service says the product
    /// compares (a history for another product would be worse than none), and only with a
    /// currency known, since a guessed "$" would misstate every figure.
    /// </summary>
    internal static bool AmazonShown(PriceAnswer answer)
        => answer is { Verdict.Comparable: true, AmazonHistory.Rows.Count: > 0 } && AmazonCurrency(answer) is not null;

    /// <summary>
    /// How the price stands against Amazon's own history: "Near Amazon's lowest ever ($8.38, Feb
    /// 2022)" when the service says so, else "25% under Amazon's average ($14.62)". Only from
    /// Amazon's own line, never a third-party seller's. Empty when it is not shown.
    /// </summary>
    internal static string AmazonLine(PriceAnswer answer)
    {
        // The range bar says the same and more, when it says anything in words.
        if (RangeShown(answer) && RangeLine(answer).Length > 0 || !AmazonShown(answer) || answer.Verdict is not { } verdict)
            return "";
        string? currency = AmazonCurrency(answer);
        var amazon = answer.AmazonHistory!.Rows!.FirstOrDefault(r => r.Type == "amazon");
        if (amazon is null)
            return "";
        if (verdict.NearAmazonLow == true && amazon.Lowest is { Price: { } low } lowest)
        {
            string month = Month(lowest.Date);
            return $"Near Amazon's lowest ever ({Money(low, currency)}{(month.Length > 0 ? ", " + month : "")})";
        }
        if (verdict.VsAmazonAveragePct is { } pct && Math.Abs(pct) >= 1 && amazon.Average is { } average)
            return $"{Math.Abs(Math.Round(pct)).ToString(CultureInfo.InvariantCulture)}% {(pct < 0 ? "under" : "over")} Amazon's average ({Money(average, currency)})";
        return "";
    }

    /// <summary>
    /// Whether Amazon's price range is drawn: there is one and its currency is known (the
    /// history's, else the page's), since a guessed "$" would misstate every figure. It is
    /// the product's own history by its ASIN, so it needs no comparison to be trusted.
    /// </summary>
    internal static bool RangeShown(PriceAnswer answer) => answer.AmazonRange is not null && AmazonCurrency(answer) is not null;

    /// <summary>Over the bar: "Amazon price history", with the seller kind it is for.</summary>
    internal static string RangeHead(AmazonRange range)
        => range.Label is { Length: > 0 } label && !string.Equals(label, "Amazon", StringComparison.OrdinalIgnoreCase)
            ? $"Amazon price history ({label})"
            : "Amazon price history";

    /// <summary>An end of the bar: "Low $23.80, Jan 2025".</summary>
    internal static string RangeEnd(string word, AmazonPricePoint? point, string? currency)
    {
        if (point?.Price is not { } price)
            return "";
        string month = Month(point.Date);
        return $"{word} {Money(price, currency)}{(month.Length > 0 ? ", " + month : "")}";
    }

    /// <summary>
    /// Under the bar: "Near its lowest on Amazon" when the service says so, else "24% below
    /// Amazon's average of $34.01", or "About Amazon's average of $34.01". Empty when nothing is known.
    /// </summary>
    internal static string RangeLine(PriceAnswer answer)
    {
        if (!RangeShown(answer))
            return "";
        var range = answer.AmazonRange!;
        if (range.AtLowest == true)
            return "Near its lowest on Amazon";
        if (range.VsAveragePct is not { } pct)
            return "";
        string of = range.Average is { } average ? " of " + Money(average, AmazonCurrency(answer)) : "";
        return Math.Abs(pct) < 1
            ? $"About Amazon's average{of}"
            : $"{Math.Abs(Math.Round(pct)).ToString(CultureInfo.InvariantCulture)}% {(pct < 0 ? "below" : "above")} Amazon's average{of}";
    }

    /// <summary>
    /// Where today's price and the average sit along the bar, 0 at the lowest and 1 at the
    /// highest: the service's position, else worked out from today's price; null when neither
    /// is known. A range of one price puts both in the middle.
    /// </summary>
    internal static (double? Today, double? Average) RangeMarks(AmazonRange range)
    {
        decimal low = range.Lowest!.Price!.Value, high = range.Highest!.Price!.Value;
        double? Along(decimal? price)
            => price is not { } p ? null : high == low ? 0.5 : Math.Clamp((double)((p - low) / (high - low)), 0, 1);
        return (range.Position ?? Along(range.Current), Along(range.Average));
    }

    /// <summary>
    /// The small line under an offer: what makes its price not one to buy at (quote only, price
    /// in cart, a mismatch, out of stock) first, then its size scaled to the page's, its
    /// condition (the store page's own over Google's), who sells it, shipping, when the sale
    /// ends, Google's older price, and "Google's store list" when its link opens Google's list.
    /// </summary>
    internal static string OfferDetail(PriceOffer offer, PricePoint? current)
    {
        string scaled = ScaledLine(offer, current);
        string? condition = offer.PageCondition is { Length: > 0 } pc ? pc : offer.Condition;
        return string.Join(" - ", new[]
        {
            offer.QuoteOnly == true ? "quote only" : null,
            offer.PriceInCart == true ? "price in cart" : null,
            offer.PriceMismatch == true ? "may be another size or version" : null,
            offer.InStock == false ? "out of stock" : null,
            offer.Direct == false ? "Google's store list" : null,
            scaled.Length > 0 ? scaled : null,
            condition is { Length: > 0 } c && !string.Equals(c, "new", StringComparison.OrdinalIgnoreCase) ? c.ToLowerInvariant() : null,
            offer.Seller is { Length: > 0 } seller ? "sold by " + seller : null,
            offer.Shipping is { } ship ? ship == 0 ? "free shipping" : "+" + Money(ship, offer.Currency) + " shipping" : null,
            SaleEnds(offer.SaleEnds) is { Length: > 0 } ends ? ends : null,
            offer.GooglePrice is { } google && google != offer.Price && offer.PriceMismatch != true ? "Google said " + Money(google, offer.Currency) : null,
        }.Where(x => x is not null));
    }

    /// <summary>"sale ends Nov 20" from the service's YYYY-MM-DD; empty when it is not one.</summary>
    internal static string SaleEnds(string? day)
        => DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? "sale ends " + at.ToString("MMM d", CultureInfo.InvariantCulture)
            : "";

    /// <summary>Beside a page coupon: the price after it, or why there is none ("terms apply", "with subscription").</summary>
    internal static string CouponSide(PageCoupon coupon, string? currency)
        => coupon.Kind == "subscribe" ? "with subscription"
            : coupon.Conditional == true ? "terms apply"
            : coupon.PriceAfter is { } after ? Money(after, currency) + " after"
            : "";

    /// <summary>One code row: the code, what is known of it, and the line under it.</summary>
    internal sealed record CodeRow(string Code, string Tag, string Line);

    /// <summary>
    /// The codes to list for the store: the person's own first (those that worked, then the
    /// rest, never those that failed), then posted ones for this product, then other posted
    /// ones, each once, at most <paramref name="most"/>.
    /// </summary>
    internal static IReadOnlyList<CodeRow> CodeRows(PriceAnswer answer, int most)
    {
        var rows = new List<CodeRow>();
        void Add(CodeRow row)
        {
            if (rows.Count < most && rows.All(r => r.Code != row.Code))
                rows.Add(row);
        }
        var mine = answer.YourCodes ?? [];
        var failedHere = mine.Where(c => c.Worked == false).Select(c => c.Code).ToHashSet();
        foreach (string c in (answer.PageCodes ?? []).Where(c => !failedHere.Contains(c)))
            Add(new CodeRow(c, "on this page", ""));
        foreach (string c in (answer.CopiedCodes ?? []).Where(c => !failedHere.Contains(c)))
            Add(new CodeRow(c, "you copied", ""));
        foreach (var c in mine.Where(c => c.Worked == true))
            Add(new CodeRow(c.Code!, "worked for you", Used(c.Last, c.Uses)));
        foreach (var c in mine.Where(c => c.Worked is null))
            Add(new CodeRow(c.Code!, "yours", Used(c.Last, c.Uses)));
        var failed = mine.Where(c => c.Worked == false).Select(c => c.Code).ToHashSet();
        var posted = answer.StoreCodes?.Codes ?? [];
        foreach (var c in posted.Where(c => c.ForThisProduct == true).Concat(posted.Where(c => c.ForThisProduct != true)))
        {
            if (failed.Contains(c.Code))
                continue;
            string when = Day(c.Posted);
            Add(new CodeRow(c.Code!, c.ForThisProduct == true ? "for this product" : "posted" + (when.Length > 0 ? " " + when : ""), c.Post ?? ""));
        }
        return rows;
    }

    private static string Used(string? last, int? uses)
    {
        string day = Day(last);
        string times = uses is > 1 ? $"used {uses} times" : "used";
        return day.Length > 0 ? $"{times}, last {day}" : times;
    }

    /// <summary>"Used here: a@b.com (Nov 3, 2026, worked)".</summary>
    internal static string SignupLine(YourSignup used)
    {
        var parts = new List<string>();
        if (Day(used.Last) is { Length: > 0 } day)
            parts.Add(day);
        if (used.Worked == true)
            parts.Add("worked");
        else if (used.Worked == false)
            parts.Add("did not work");
        return "Used here: " + used.Account + (parts.Count > 0 ? " (" + string.Join(", ", parts) + ")" : "");
    }

    /// <summary>Whether the panel has a welcome-offer part: the page shows one, or an account was used here before.</summary>
    internal static bool WelcomeShown(PriceAnswer answer) => (answer.SignupOffers?.Count ?? 0) > 0 || (answer.YourSignups?.Count ?? 0) > 0;

    /// <summary>
    /// The status line while Glitch Deals runs: "Running in the background. 12 of 250 searches
    /// used", parts left out that it did not say. Null when there is nothing to say.
    /// </summary>
    internal static string? StatusLine(DealsStatus? status)
    {
        if (status is null)
            return null;
        string running = status.Background == true ? "Running in the background" : "Running";
        return status is { Used: { } used, Budget: { } budget and > 0 }
            ? $"{running}. {used.ToString("N0", CultureInfo.InvariantCulture)} of {budget.ToString("N0", CultureInfo.InvariantCulture)} searches used"
            : running;
    }

    /// <summary>The line under that: the verdict, and whether it is the lowest the page has shown.</summary>
    internal static string VerdictLine(PriceAnswer answer)
    {
        var parts = new List<string>();
        if (Verdict(answer.Verdict) is { Length: > 0 } verdict)
            parts.Add(answer.Typical?.ForSize is { Length: > 0 } size ? verdict + " for " + size : verdict);
        if (answer.Verdict is { AtLowestSeen: true } && (answer.History?.Count ?? 0) >= 2)
            parts.Add("lowest seen");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// The panel the toolbar's tag drops on a shop's product page: the product, its price with
/// how it compares, the price history Glitch Deals has kept for it, and other stores' offers
/// once compared. On Amazon, a bar of Amazon's own price range with today's price on it; its
/// table, chart and every other link are on the Savings page, the panel's one way out besides
/// its offers. It never takes the keyboard. Compare prices is the only thing that sends the
/// product's name out of the computer (through Glitch Deals; on Amazon its ASIN as well, to
/// camelcamelcamel), and only when pressed.
/// </summary>
internal sealed class PriceFlyout : FlyoutPanel
{
    /// <summary>The most offers listed; the full search has the rest.</summary>
    internal const int MaxOffers = 5;

    private readonly Action _compare;
    private readonly Action _start;
    private readonly Action<string> _openSearch;
    private readonly Action<string> _openOffer;
    private Font _bold = null!;
    private Font _small = null!;
    private PriceView _view = PriceView.Reading;
    private Rectangle _header, _name, _summary, _unit, _verdict, _amazon, _cheaper, _range, _chart, _lowest;
    private readonly List<(HotSpot Spot, PriceOffer Offer)> _offerRows = new();
    private readonly List<Rectangle> _noteRows = new();
    private Rectangle _status;
    private HotSpot? _compareSpot, _searchSpot;
    private readonly Action _tryCodes;
    private readonly Action<string> _copyCode;
    private readonly Action<string> _applyCode;
    private readonly Action _noteAccount;
    private Font _strike = null!;
    private Font _code = null!;
    private Rectangle _couponHead, _codeHead, _tryLine, _welcomeHead;
    private readonly List<(Rectangle Row, PageCoupon Coupon)> _couponRows = new();
    private readonly List<(HotSpot Spot, PriceText.CodeRow Code)> _codeRows = new();
    private readonly List<(Rectangle Row, string Text, bool Dim)> _welcomeRows = new();
    private HotSpot? _noteSpot;
    private string? _copied;

    /// <summary>The most page coupons, codes and welcome lines listed.</summary>
    internal const int MaxCoupons = 3, MaxCodeRows = 4, MaxWelcome = 2;

    /// <param name="compare">Starts a comparison for the product shown.</param>
    /// <param name="openSearch">Opens the full search for a product name.</param>
    /// <param name="openOffer">Opens a store's page for its offer.</param>
    /// <param name="start">Starts Glitch Deals (Start Glitch Deals, shown while it is not running).</param>
    /// <param name="tryCodes">Try codes, at a checkout.</param>
    /// <param name="copyCode">Copies a code to the clipboard.</param>
    /// <param name="noteAccount">Asks which of the person's accounts was used for the store's welcome offer.</param>
    /// <param name="applyCode">At a checkout: puts one code into the store's code box.</param>
    public PriceFlyout(Action compare, Action<string> openSearch, Action<string> openOffer, Action start,
        Action? tryCodes = null, Action<string>? copyCode = null, Action? noteAccount = null, Action<string>? applyCode = null)
    {
        _applyCode = applyCode ?? (_ => { });
        _tryCodes = tryCodes ?? (() => { });
        _copyCode = copyCode ?? (_ => { });
        _noteAccount = noteAccount ?? (() => { });
        _compare = compare;
        _start = start;
        _openSearch = openSearch;
        _openOffer = openOffer;
        EnsureFonts();
        AccessibleName = "Price check";
    }

    protected override bool TakesFocus => false;

    /// <summary>
    /// While it lists codes, a click in its own window's page leaves it up: the person clicks into
    /// the checkout's code box to paste one, and the panel going then lost the code (asked for
    /// 2026-11-16). Its tag, a click outside the window, or another app on its monitor still close it.
    /// </summary>
    protected override bool StaysForPageClicks => _codeRows.Count > 0 || _view.Checkout;

    internal PriceView View => _view;

    protected override void MakeFonts()
    {
        base.MakeFonts();
        _bold?.Dispose();
        _small?.Dispose();
        _strike?.Dispose();
        _code?.Dispose();
        _bold = MakeFont("Segoe UI Semibold", 10.5f);
        _small = MakeFont("Segoe UI", 8.5f);
        _code = MakeFont("Consolas", 9.5f);
        _strike = new Font(Font, FontStyle.Strikeout);
    }

    public void ShowFromButton(Form owner, Control button) => ShowFrom(owner, button);

    public void SetView(PriceView view)
    {
        if (view == _view)
            return;
        if (!ReferenceEquals(view.Answer, _view.Answer))
            _copied = null;
        _view = view;
        if (Visible)
            Relayout();
    }

    /// <summary>The offers worth listing: priced, cheapest first as the service sends them, at most <see cref="MaxOffers"/>.</summary>
    // Offers whose price is not one to buy at now (a quote, in the cart, a mismatch, out of stock) last.
    internal static IReadOnlyList<PriceOffer> OffersToList(PriceAnswer? answer)
        => (answer?.Offers ?? []).Where(o => o.Price is not null && !string.IsNullOrWhiteSpace(o.Store)).OrderBy(o => o.Doubtful).Take(MaxOffers).ToList();

    /// <summary>Whether an offer's address may be opened: a web page, never a script or a file.</summary>
    internal static bool Openable(string? url) => GlitchDeals.OfferUrl(url) is not null;

    // How much of each list is laid out: less, step by step, when the panel would not fit the screen.
    private int _offersShown = MaxOffers, _couponsShown = MaxCoupons, _codesShown = MaxCodeRows, _welcomeShown = MaxWelcome, _notesShown = 2;
    private bool _chartShown = true;

    /// <summary>
    /// What is listed at each step of fitting the panel to the screen (asked of a review: every
    /// part shown could pass a 1080-line screen at 150%): all, then fewer offers, coupons, codes
    /// and notes, then no chart and one of each. The buttons are always there.
    /// </summary>
    internal static (int Offers, int Coupons, int Codes, int Welcome, int Notes, bool Chart) Step(int step) => step switch
    {
        0 => (MaxOffers, MaxCoupons, MaxCodeRows, MaxWelcome, 2, true),
        1 => (3, 2, 2, 1, 1, true),
        _ => (2, 1, 1, 1, 0, false),
    };

    protected override Size LayOut()
    {
        Size size = default;
        int room = Room.Height - S(16);
        for (int step = 0; step <= 2; step++)
        {
            if (step > 0)
                DropSpots();
            (_offersShown, _couponsShown, _codesShown, _welcomeShown, _notesShown, _chartShown) = Step(step);
            size = LayOutStep();
            if (size.Height <= room)
                break;
        }
        return size;
    }

    private Size LayOutStep()
    {
        int width = S(340);
        int pad = S(8);
        int left = S(16), inner = width - S(32);
        int y = pad;
        _header = new Rectangle(left, y, inner, S(26));
        y += _header.Height;
        _name = new Rectangle(left, y, inner, S(22));
        y += _name.Height;
        _summary = new Rectangle(left, y, inner, S(20));
        y += _summary.Height;
        _unit = Rectangle.Empty;
        if (PriceText.UnitLine(_view.Answer?.Current).Length > 0)
        {
            _unit = new Rectangle(left, y, inner, S(18));
            y += _unit.Height;
        }
        _verdict = Rectangle.Empty;
        if (_view.Answer is { } said && PriceText.VerdictLine(said).Length > 0)
        {
            _verdict = new Rectangle(left, y, inner, S(18));
            y += _verdict.Height;
        }
        _amazon = Rectangle.Empty;
        if (_view.Answer is { } judged && PriceText.AmazonLine(judged).Length > 0)
        {
            _amazon = new Rectangle(left, y, inner, S(18));
            y += _amazon.Height;
        }
        _cheaper = Rectangle.Empty;
        if (_view.Answer is { } told && PriceText.CheaperLine(told).Length > 0)
        {
            _cheaper = new Rectangle(left, y, inner, S(18));
            y += _cheaper.Height;
        }
        _range = Rectangle.Empty;
        if (_view.Answer is { } ranged && PriceText.RangeShown(ranged))
        {
            y += S(6);
            int lines = S(18) + S(18) + S(16) + (PriceText.RangeLine(ranged).Length > 0 ? S(18) : 0);
            _range = new Rectangle(left, y, inner, lines);
            // Apart from this page's own history line below, which is another series.
            y += _range.Height + S(8);
        }
        else if (_view.Answer is { AmazonHistoryPending: true })
        {
            y += S(6);
            _range = new Rectangle(left, y, inner, S(18));
            y += _range.Height;
        }
        y += S(6);

        var answer = _view.Answer;
        _chart = Rectangle.Empty;
        _lowest = Rectangle.Empty;
        if (_chartShown && (answer?.History?.Count(h => h.Price is not null) ?? 0) >= 2)
        {
            _chart = new Rectangle(left, y, inner, S(44));
            y += _chart.Height + S(2);
        }
        if (answer?.Lowest is { Price: not null })
        {
            _lowest = new Rectangle(left, y, inner, S(18));
            y += _lowest.Height + S(4);
        }

        _offerRows.Clear();
        foreach (var offer in OffersToList(answer).Take(_offersShown))
        {
            var bounds = new Rectangle(pad, y, width - pad * 2, S(30));
            string? url = offer.Url;
            var spot = new HotSpot(bounds, Openable(url) ? () => _openOffer(url!) : null, $"{offer.Store} {PriceText.Money(offer.Price, offer.Currency)}", Tip: Openable(url) ? url : null);
            AddSpot(spot);
            _offerRows.Add((spot, offer));
            y += bounds.Height;
        }

        // Coupons the page shows.
        _couponRows.Clear();
        _couponHead = Rectangle.Empty;
        var coupons = (answer?.PageCoupons ?? []).Take(_couponsShown).ToList();
        if (coupons.Count > 0)
        {
            y += S(6);
            _couponHead = new Rectangle(left, y, inner, S(18));
            y += _couponHead.Height;
            foreach (var coupon in coupons)
            {
                _couponRows.Add((new Rectangle(left, y, inner, S(18)), coupon));
                y += S(18);
            }
        }

        // Codes for the store: a click copies one.
        _codeRows.Clear();
        _codeHead = Rectangle.Empty;
        var codes = answer is null ? [] : PriceText.CodeRows(answer, _codesShown);
        if (codes.Count > 0 || answer?.StoreCodesPending == true)
        {
            y += S(6);
            _codeHead = new Rectangle(left, y, inner, S(18));
            y += _codeHead.Height;
            foreach (var row in codes)
            {
                string code = row.Code;
                // At a checkout a click puts the code in; anywhere else it copies it.
                bool checkout = _view.Checkout;
                var spot = new HotSpot(new Rectangle(pad, y, width - pad * 2, S(32)),
                    () => { if (checkout && !_view.Trying) _applyCode(code); else { _copyCode(code); _copied = code; } Relayout(); }, code,
                    Tip: checkout ? "Put " + code + " in the code box and apply it" : "Copy " + code + " (kept for this store's checkout)", KeepOpen: true);
                AddSpot(spot);
                _codeRows.Add((spot, row));
                y += spot.Bounds.Height;
            }
        }
        _tryLine = Rectangle.Empty;
        if (_view.TryLine is { Length: > 0 })
        {
            y += S(4);
            _tryLine = new Rectangle(left, y, inner, S(18));
            y += _tryLine.Height;
        }

        // A first-order or signup discount, and which of the person's accounts got it here.
        _welcomeRows.Clear();
        _welcomeHead = Rectangle.Empty;
        _noteSpot = null;
        if (answer is not null && PriceText.WelcomeShown(answer))
        {
            y += S(6);
            _welcomeHead = new Rectangle(left, y, inner, S(18));
            y += _welcomeHead.Height;
            foreach (string offer in (answer.SignupOffers ?? []).Take(1))
            {
                _welcomeRows.Add((new Rectangle(left, y, inner, S(18)), offer, false));
                y += S(18);
            }
            foreach (var used in (answer.YourSignups ?? []).Take(_welcomeShown))
            {
                _welcomeRows.Add((new Rectangle(left, y, inner, S(18)), PriceText.SignupLine(used), true));
                y += S(18);
            }
            _noteSpot = new HotSpot(new Rectangle(pad, y, width - pad * 2, S(26)), _noteAccount, "Note an account you used here...",
                Tip: "Which of your own accounts got this store's welcome discount. Kept only on this computer.");
            AddSpot(_noteSpot);
            y += _noteSpot.Bounds.Height;
        }

        _noteRows.Clear();
        foreach (var _ in (answer?.Notes ?? []).Take(_notesShown))
        {
            _noteRows.Add(new Rectangle(left, y, inner, S(18)));
            y += S(18);
        }

        _status = Rectangle.Empty;
        if ((!_view.ServiceDown || _view.Checkout) && _view.Status is { Length: > 0 })
        {
            y += S(4);
            _status = new Rectangle(left, y, inner, S(18));
            y += _status.Height;
        }

        y += S(8);
        int half = (width - pad * 2 - S(4)) / 2;
        // While Glitch Deals is not running, the first button starts it. At a checkout the first
        // button tries codes (the page's own need no Glitch Deals), and while it is down the second
        // one starts it in place of the Savings page, which needs it running.
        HotSpot StartSpot(Rectangle at) => new(at,
            _view.CanStart && !_view.Starting ? _start : null,
            _view.Starting ? "Starting..." : "Start Glitch Deals",
            Tip: "Starts your Glitch Deals price service on this computer, with no window, and its background checks.", KeepOpen: true);
        var first = new Rectangle(pad, y, half, S(36));
        var second = new Rectangle(pad + half + S(4), y, half, S(36));
        _compareSpot = _view.Checkout
            ? new HotSpot(first, _view.CanTry ? _tryCodes : null,
                _view.Trying ? "Trying codes..." : "Try codes",
                Tip: "Types each code into this checkout's code box and presses its Apply button, then keeps the one that takes most off. Never places the order.", KeepOpen: true)
            : _view.ServiceDown
            ? StartSpot(first)
            : new HotSpot(first,
                _view.CanCompare && !_view.Comparing ? _compare : null,
                _view.Comparing ? "Comparing..." : "Compare prices", Tip: "Looks the product up at other stores. Sends its name to Glitch Deals' search services, and on Amazon its ASIN to camelcamelcamel for its price history.", KeepOpen: true);
        string? query = _view.SearchQuery;
        _searchSpot = _view is { Checkout: true, ServiceDown: true }
            ? StartSpot(second)
            : new HotSpot(second, query is null ? null : () => _openSearch(query), "Open Savings page");
        AddSpot(_compareSpot);
        AddSpot(_searchSpot);
        y += S(36) + pad;
        return new Size(width, y);
    }

    protected override void PaintContent(Graphics g)
    {
        DrawLabel(g, "Price check", _small, _header, Theme.TextDim);
        var answer = _view.Answer;
        string name = answer?.Product?.Name is { Length: > 0 } matched ? matched : _view.Headline;
        DrawLabel(g, name, _bold, _name, Theme.Text);
        string summary = answer is null ? _view.Detail : PriceText.PriceLine(answer) is { Length: > 0 } s ? s : _view.Detail;
        DrawLabel(g, summary, Font, _summary, Theme.Text);
        if (!_unit.IsEmpty && answer is not null)
            DrawLabel(g, PriceText.UnitLine(answer.Current), _small, _unit, Theme.TextDim);
        if (!_verdict.IsEmpty && answer is not null)
        {
            var verdictColor = answer.Verdict is { Comparable: true, Label: "good" } ? Theme.Accent : Theme.TextDim;
            DrawLabel(g, PriceText.VerdictLine(answer), _small, _verdict, verdictColor);
        }
        if (!_amazon.IsEmpty && answer is not null)
        {
            var amazonColor = answer.Verdict is { NearAmazonLow: true } ? Theme.Accent : Theme.TextDim;
            DrawLabel(g, PriceText.AmazonLine(answer), _small, _amazon, amazonColor);
        }
        if (!_cheaper.IsEmpty && answer is not null)
            DrawLabel(g, PriceText.CheaperLine(answer), _small, _cheaper, Theme.TextDim);

        if (!_range.IsEmpty && answer is not null)
        {
            if (PriceText.RangeShown(answer))
                PaintRange(g, answer);
            else
                DrawLabel(g, "Reading Amazon's price history...", _small, _range, Theme.TextDim);
        }

        if (!_chart.IsEmpty && answer?.History is { } history)
            PaintHistory(g, history);
        if (!_lowest.IsEmpty && answer?.Lowest is { } lowest)
        {
            string day = PriceText.Day(lowest.At);
            DrawLabel(g, $"Lowest seen {PriceText.Money(lowest.Price, answer.Current?.Currency)}{(day.Length > 0 ? " on " + day : "")}", _small, _lowest, Theme.TextDim);
        }

        foreach (var (spot, offer) in _offerRows)
        {
            PaintHover(g, spot);
            var r = spot.Bounds;
            string price = PriceText.Money(offer.Price, offer.Currency);
            int priceWidth = S(96);
            DrawLabel(g, offer.Store ?? "", Font, new Rectangle(r.X + S(8), r.Y, r.Width - priceWidth - S(16), S(18)), spot.Enabled ? Theme.Text : Theme.TextDim);
            string detail = PriceText.OfferDetail(offer, answer?.Current);
            if (detail.Length > 0)
                DrawLabel(g, detail, _small, new Rectangle(r.X + S(8), r.Y + S(16), r.Width - priceWidth - S(16), S(14)), Theme.TextDim);
            DrawLabel(g, price, offer.QuoteOnly == true || offer.PriceMismatch == true ? _strike : Font, new Rectangle(r.Right - priceWidth - S(8), r.Y, priceWidth, S(18)),
                offer.Doubtful ? Theme.TextDim : Theme.Text, right: true);
        }

        if (!_couponHead.IsEmpty)
            DrawLabel(g, "Coupons on this page", _small, _couponHead, Theme.TextDim);
        foreach (var (row, coupon) in _couponRows)
        {
            string side = PriceText.CouponSide(coupon, answer?.Current?.Currency);
            int sideWidth = side.Length > 0 ? TextRenderer.MeasureText(side, _small).Width : 0;
            DrawLabel(g, coupon.Text ?? "", Font, new Rectangle(row.X, row.Y, row.Width - sideWidth - S(8), row.Height), Theme.Text);
            if (side.Length > 0)
                DrawLabel(g, side, _small, new Rectangle(row.Right - sideWidth, row.Y, sideWidth, row.Height), coupon.PriceAfter is not null && coupon.Conditional != true ? Theme.Accent : Theme.TextDim, right: true);
        }

        if (!_codeHead.IsEmpty)
            DrawLabel(g, _codeRows.Count == 0 ? "Looking for codes for this store..." : _view.Checkout ? "Codes, not checked. Click one to apply it" : "Codes, not checked. Click to copy", _small, _codeHead, Theme.TextDim);
        foreach (var (spot, row) in _codeRows)
        {
            PaintHover(g, spot);
            var r = spot.Bounds;
            string tag = _copied == row.Code ? "copied" : row.Tag;
            int tagWidth = TextRenderer.MeasureText(tag, _small).Width;
            DrawLabel(g, row.Code, _code, new Rectangle(r.X + S(8), r.Y, r.Width - tagWidth - S(24), S(18)), Theme.Text);
            DrawLabel(g, tag, _small, new Rectangle(r.Right - tagWidth - S(8), r.Y, tagWidth, S(18)), row.Tag == "worked for you" || _copied == row.Code ? Theme.Accent : Theme.TextDim, right: true);
            if (row.Line.Length > 0)
                DrawLabel(g, row.Line, _small, new Rectangle(r.X + S(8), r.Y + S(16), r.Width - S(16), S(14)), Theme.TextDim);
        }
        if (!_tryLine.IsEmpty && _view.TryLine is { } tryLine)
            DrawLabel(g, tryLine, _small, _tryLine, _view.TryGood ? Theme.Accent : Theme.TextDim);

        if (!_welcomeHead.IsEmpty)
            DrawLabel(g, "Welcome offer", _small, _welcomeHead, Theme.TextDim);
        foreach (var (row, text, dim) in _welcomeRows)
            DrawLabel(g, text, dim ? _small : Font, row, dim ? Theme.TextDim : Theme.Text);
        if (_noteSpot is { } note)
        {
            PaintHover(g, note);
            DrawLabel(g, note.Spoken, _small, new Rectangle(note.Bounds.X + S(8), note.Bounds.Y, note.Bounds.Width - S(16), note.Bounds.Height), Theme.TextDim);
        }

        var notes = (answer?.Notes ?? []).Take(2).ToList();
        for (int i = 0; i < _noteRows.Count && i < notes.Count; i++)
            DrawLabel(g, ProductPage.Line(notes[i], 200), _small, _noteRows[i], Theme.TextDim);

        if (!_status.IsEmpty && _view.Status is { } status)
            DrawLabel(g, status, _small, _status, Theme.TextDim);

        var compare = _compareSpot!;
        using (var pen = new Pen(Theme.Border))
            g.DrawLine(pen, S(12), compare.Bounds.Top - S(4), Width - S(12), compare.Bounds.Top - S(4));
        foreach (var spot in new[] { compare, _searchSpot! })
        {
            PaintHover(g, spot);
            DrawLabel(g, spot.Spoken, Font, spot.Bounds, spot.Enabled ? Theme.Text : Theme.TextDim, center: true);
        }
    }

    /// <summary>
    /// Amazon's price range: a heading, a bar from the lowest to the highest with a tick at the
    /// average and a dot at today's price, the two ends' prices under it, and how today's
    /// price stands.
    /// </summary>
    private void PaintRange(Graphics g, PriceAnswer answer)
    {
        var range = answer.AmazonRange!;
        string? currency = PriceText.AmazonCurrency(answer);
        var r = _range;
        DrawLabel(g, PriceText.RangeHead(range), _small, new Rectangle(r.X, r.Y, r.Width, S(18)), Theme.TextDim);

        // The bar, with room either side for the dot to sit at an end.
        int dot = S(10);
        var bar = new Rectangle(r.X + dot / 2, r.Y + S(18) + S(7), r.Width - dot, S(4));
        var (today, average) = PriceText.RangeMarks(range);
        var old = g.SmoothingMode;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var track = new SolidBrush(Theme.Border))
            FillPill(g, track, bar);
        if (today is { } along)
        {
            // From the lowest up to today, in the accent: how far above its low it is.
            float x = bar.Left + (float)(bar.Width * along);
            using var filled = new SolidBrush(Color.FromArgb(150, Theme.Accent));
            FillPill(g, filled, new RectangleF(bar.Left, bar.Top, Math.Max(bar.Height, x - bar.Left), bar.Height));
        }
        if (average is { } middle)
        {
            float x = bar.Left + (float)(bar.Width * middle);
            using var pen = new Pen(Theme.TextDim, Math.Max(1f, S(2) / 1.5f));
            g.DrawLine(pen, x, bar.Top - S(4), x, bar.Bottom + S(4));
        }
        if (today is { } at)
        {
            float x = bar.Left + (float)(bar.Width * at);
            float cy = bar.Top + bar.Height / 2f;
            using var ring = new SolidBrush(Theme.MenuBg);
            g.FillEllipse(ring, x - dot / 2f - S(2), cy - dot / 2f - S(2), dot + S(4), dot + S(4));
            using var fill = new SolidBrush(range.AtLowest == true ? Theme.Live : Theme.Accent);
            g.FillEllipse(fill, x - dot / 2f, cy - dot / 2f, dot, dot);
        }
        g.SmoothingMode = old;

        int endsY = r.Y + S(18) + S(18);
        int halfWidth = r.Width / 2;
        DrawLabel(g, PriceText.RangeEnd("Low", range.Lowest, currency), _small, new Rectangle(r.X, endsY, halfWidth, S(16)), Theme.TextDim);
        DrawLabel(g, PriceText.RangeEnd("High", range.Highest, currency), _small, new Rectangle(r.X + halfWidth, endsY, r.Width - halfWidth, S(16)), Theme.TextDim, right: true);
        if (PriceText.RangeLine(answer) is { Length: > 0 } line)
        {
            var color = range.AtLowest == true ? Theme.Live : range.VsAveragePct is < -1 ? Theme.Text : Theme.TextDim;
            DrawLabel(g, line, _small, new Rectangle(r.X, endsY + S(16), r.Width, S(18)), color);
        }
    }

    /// <summary>A rectangle with fully rounded ends.</summary>
    private static void FillPill(Graphics g, Brush brush, RectangleF r)
    {
        float d = Math.Min(r.Height, r.Width);
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 90, 180);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 180);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    /// <summary>The page's prices over time, oldest left, as a line with a dot on the latest.</summary>
    private void PaintHistory(Graphics g, IReadOnlyList<PriceSeen> history)
    {
        var points = HistoryPoints(history, _chart);
        if (points.Count < 2)
            return;
        using (var pen = new Pen(Theme.Accent, Math.Max(1f, S(2) / 1.5f)))
            g.DrawLines(pen, points.ToArray());
        var last = points[^1];
        int d = S(6);
        using var dot = new SolidBrush(Theme.Accent);
        g.FillEllipse(dot, last.X - d / 2f, last.Y - d / 2f, d, d);
    }

    /// <summary>
    /// Where each priced point of the history goes in <paramref name="area"/>: evenly across it in
    /// order, the cheapest at the bottom and the dearest at the top (a flat line in the middle
    /// when they are all one price).
    /// </summary>
    internal static List<PointF> HistoryPoints(IReadOnlyList<PriceSeen> history, Rectangle area)
    {
        var prices = history.Where(h => h.Price is not null).Select(h => (double)h.Price!.Value).ToList();
        var points = new List<PointF>();
        if (prices.Count < 2 || area.Width <= 0 || area.Height <= 0)
            return points;
        double min = prices.Min(), max = prices.Max();
        for (int i = 0; i < prices.Count; i++)
        {
            float x = area.Left + (float)(area.Width - 1) * i / (prices.Count - 1);
            float y = max == min
                ? area.Top + area.Height / 2f
                : area.Bottom - 1 - (float)((prices[i] - min) / (max - min) * (area.Height - 1));
            points.Add(new PointF(x, y));
        }
        return points;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bold.Dispose();
            _small.Dispose();
            _strike.Dispose();
            _code.Dispose();
        }
        base.Dispose(disposing);
    }
}
