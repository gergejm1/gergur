using System.Text.Json;

namespace Gergur.Shopping;

/// <summary>What a look at a checkout page found: a code box, its Apply button, and the order total shown.</summary>
/// <param name="Box">A promo or coupon code box is on the page (a gift card or card number box never counts).</param>
/// <param name="Apply">Its own Apply button was found next to it.</param>
/// <param name="Total">The order total the page shows, or null.</param>
/// <param name="Refused">The page says near the box that the code was not taken ("invalid", "expired").</param>
/// <param name="Applied">The code box area shows a code applied, with a way to remove it.</param>
public sealed record CodeBoxLook(bool Box, bool Apply, decimal? Total, bool Refused, bool Applied)
{
    /// <summary>The words of the code box's area, short: to tell a new refusal from one left from before, and to see a code applied.</summary>
    public string Note { get; init; } = "";

    /// <summary>The code box has something in it already.</summary>
    public bool Filled { get; init; }

    /// <summary>What is in the box, when it reads as a code: to tell a code Gergur typed itself from the person's.</summary>
    public string? Value { get; init; }
}

/// <summary>
/// The page side of codes at a store's checkout (see "Price check" in CLAUDE.md): reading
/// coupon and welcome-offer texts off a page, finding a checkout's code box, typing a code into
/// it and pressing its own Apply button, and reading the total. Everything here runs in the
/// page's own world, so a page can answer what it likes; what comes back is cut to clean
/// values before it is used.
///
/// What it never does: press anything but the code box's own Apply (or Remove, for a code it
/// put in) button. The buttons are found by their words, and anything that reads as placing
/// the order, paying or going on ("place order", "pay", "checkout", "continue", "buy") is
/// refused even when it also says apply. It never presses Enter in the box, since in a form
/// that can submit the whole order. It never types into a box that reads as a gift card,
/// card number, security code, PIN, email, phone or address.
/// </summary>
public static class Checkout
{
    // Shared by every script: find the code box, its Apply and Remove buttons, and the total.
    private const string Helpers = """
          const seen = el => !!el && el.getClientRects().length > 0 && getComputedStyle(el).visibility !== "hidden";
          const words = el => ((el.innerText || el.textContent || el.value || "") + "").replace(/\s+/g, " ").trim();
          const CODE = /promo|coupon|discount|offer.?code|savings.?code|source.?code/i;
          // Never a stored-value box (gift card, voucher, store credit, points): five wrong codes
          // there can lock it. "Discount code or gift card" (one box for both) is a code box.
          const NOT_CODE = /gift.?card|giftcard|voucher|store.?credit|balance|reward|loyalty|points|card.?number|cc-|cvv|cvc|security.?code|\bpin\b|e-?mail|phone|zip|postal|address|search|password|account/i;
          const BOTH = /(discount|promo|coupon) code,? or gift ?card/i;
          const NEVER = /place|order|pay|check.?out|continue|purchase|buy|confirm|submit.?order|complete|next|proceed|review/i;
          const describe = input => {
            const parts = [input.name, input.id, input.placeholder, input.getAttribute("aria-label"), input.getAttribute("autocomplete"), input.getAttribute("data-testid")];
            if (input.id) { const l = document.querySelector('label[for="' + CSS.escape(input.id) + '"]'); if (l) parts.push(words(l)); }
            const wrap = input.closest("label"); if (wrap) parts.push(words(wrap));
            return parts.filter(Boolean).join(" ").slice(0, 400);
          };
          // The words just around a box with no name of its own ("Promo Code" written over it): up
          // from it while what holds it says little, three levels at most, never past another box.
          const around = input => {
            let at = input, said = "";
            for (let i = 0; i < 3 && at.parentElement && !/^(BODY|HTML|MAIN|FORM)$/.test(at.parentElement.tagName); i++) {
              at = at.parentElement;
              if (Array.from(at.querySelectorAll("input")).some(o => o !== input && seen(o) && /^(text|search|email|tel|password|number|)$/i.test(o.type || ""))) break;
              const w = words(at);
              if (w.length > 120) break;
              said = w;
            }
            return said;
          };
          const findBox = () => {
            const inputs = Array.from(document.querySelectorAll("input")).slice(0, 400);
            for (const i of inputs) {
              const type = (i.type || "text").toLowerCase();
              if (type !== "text" && type !== "search" && type !== "") continue;
              if (i.disabled || i.readOnly || !seen(i)) continue;
              const own = describe(i);
              // Its own name first; the words around it only when its own say nothing either way.
              const d = CODE.test(own) || NOT_CODE.test(own) ? own : (own + " " + around(i)).trim();
              if (CODE.test(d) && (!NOT_CODE.test(d) || BOTH.test(d) && !NOT_CODE.test(d.replace(BOTH, "")))) return i;
            }
            return null;
          };
          // Buttons only, never a link (it can go anywhere).
          const pressables = root => Array.from(root.querySelectorAll('button, input[type="submit"], input[type="button"], [role="button"]')).slice(0, 200);
          // Up from the box, never past an area holding another box: there its buttons are
          // that box's (a gift card's Apply), not this one's.
          const others = (at, box) => Array.from(at.querySelectorAll("input, select, textarea")).some(i => i !== box && i.type !== "hidden" && i.type !== "checkbox" && i.type !== "radio" && seen(i));
          // A button that submits a form submits all of it: pressed only when that form is the
          // code box's own, holding no other box and nothing that reads as ordering or paying.
          const submits = b => !!b.form && (b.tagName === "BUTTON" ? (b.getAttribute("type") || "submit").toLowerCase() === "submit" : (b.type || "").toLowerCase() === "submit");
          const safe = (b, box) => !submits(b) || b.form === box.form && !others(b.form, box)
            && !pressables(b.form).some(o => o !== b && NEVER.test(words(o) || (o.getAttribute("aria-label") || "")));
          const near = (box, test) => {
            let at = box.parentElement;
            for (let depth = 0; at && depth < 5 && !others(at, box); depth++, at = at.parentElement) {
              for (const b of pressables(at)) {
                if (b === box || !seen(b) || b.disabled || !safe(b, box)) continue;
                const w = words(b) || (b.getAttribute("aria-label") || "");
                if (w.length > 0 && w.length <= 30 && test(w) && !NEVER.test(w)) return b;
              }
            }
            return null;
          };
          const APPLY = /^(apply|apply (promo |coupon |discount )?code|apply coupon|apply promo|apply discount|redeem|redeem code|use code|add code)$/i;
          const REMOVE = /^(remove|remove code|remove coupon|remove promo( code)?|clear|x|\u00d7|\u2715)$/i;
          const findApply = box => near(box, w => APPLY.test(w));
          // The box's own area: up from it while that holds no other box, four levels at most.
          const codeArea = box => { let at = box; for (let i = 0; i < 4 && at.parentElement && !/^(BODY|HTML)$/.test(at.parentElement.tagName) && !others(at.parentElement, box); i++) at = at.parentElement; return at; };
          const moneyIn = t => { const m = t.match(/[$\u00a3\u20ac]\s?[0-9][0-9,]*(\.[0-9]{2})?/g); return m ? m[m.length - 1] : null; };
          // By the words "total" in the page's text, so a long page (a store's menus are thousands
          // of elements before the order summary) is read to its end; the last one shown wins.
          const findTotal = () => {
            const all = [], held = new Set(), until = performance.now() + 60;
            const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_TEXT);
            for (let n = 0, node; (node = walker.nextNode()) && n < 60000; n++) {
              if ((n & 255) === 0 && performance.now() > until) break;
              if (!/total/i.test(node.nodeValue || "")) continue;
              const el = node.parentElement;
              if (el && !held.has(el)) { held.add(el); all.push(el); }
              // The order summary is near the end: keep the last ones.
              if (all.length > 300) all.shift();
            }
            let found = null;
            for (const el of all) {
              if (el.childElementCount > 4 || !seen(el)) continue;
              const own = words(el);
              if (own.length === 0 || own.length > 60) continue;
              if (!/\b(order |estimated |grand )?total\b/i.test(own) || /sub.?total|item.?s? total|savings|you save|before/i.test(own)) continue;
              const money = moneyIn(own) || (el.parentElement && words(el.parentElement).length <= 80 ? moneyIn(words(el.parentElement)) : null);
              if (money) found = money;
            }
            return found;
          };
          const look = () => {
            const box = findBox();
            const area = box ? codeArea(box) : document.body;
            const text = words(area).slice(0, 2000);
            return {
              box: !!box,
              filled: !!box && (box.value || "").trim().length > 0,
              value: box ? (box.value || "").replace(/\s+/g, "").slice(0, 40) : "",
              note: box ? text.slice(0, 300) : "",
              apply: !!(box && findApply(box)),
              total: findTotal(),
              refused: !!box && /invalid|not valid|isn.t valid|expired|not applicable|does ?n.t apply|does not apply|cannot be applied|can.t be applied|not eligible|not recogni[sz]ed|no longer|unable to apply|try another/i.test(text),
              applied: /applied|code:|discount:|you saved|savings/i.test(text) && !!(box ? near(box, w => REMOVE.test(w)) : null)
            };
          };
        """;

    /// <summary>Answers a JSON string of a <see cref="CodeBoxLook"/>: what the checkout shows now.</summary>
    public const string LookScript = "(() => {" + Helpers + "return JSON.stringify(look()); })()";

    /// <summary>
    /// The script that types <paramref name="code"/> into the code box and presses its own Apply
    /// button. Answers "typed", or what stopped it: "nobox", "noapply". The code must already
    /// be clean (<see cref="GlitchDeals.CleanCode"/>); it is written into the script as a JSON
    /// string either way.
    /// </summary>
    public static string TypeScript(string code)
        => "(() => {" + Helpers + """
              const box = findBox();
              if (!box) return "nobox";
              const apply = findApply(box);
              if (!apply) return "noapply";
              box.focus();
              // The framework's own setter, so React and Vue see the change.
              const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set;
              set.call(box, CODE_TEXT);
              box.dispatchEvent(new Event("input", { bubbles: true }));
              box.dispatchEvent(new Event("change", { bubbles: true }));
              apply.click();
              return "typed";
            })()
            """.Replace("CODE_TEXT", JsonSerializer.Serialize(code));

    /// <summary>Presses the code area's Remove button, when there is one. Answers "removed" or "none".</summary>
    public const string RemoveScript = "(() => {" + Helpers + """
          const box = findBox();
          const b = box ? near(box, w => REMOVE.test(w)) : null;
          if (!b) return "none";
          b.click();
          return "removed";
        })()
        """;

    /// <summary>
    /// Run in every page as it is created: when the person presses a code box's Apply button
    /// (or Enter in the box), the code in it is posted as GERGUR_CODE:CODE, for Glitch Deals'
    /// list of codes the person used at that store. Only the person's own presses
    /// (<c>isTrusted</c>), so Try codes' own do not count; anything a page posts this way is
    /// cleaned before it is kept, and is kept for that page's store only.
    /// </summary>
    public const string WatchScript = "(() => { try {" + Helpers + """
          const send = box => {
            const code = (box.value || "").replace(/\s+/g, "").slice(0, 30);
            if (code.length >= 3) try { window.chrome.webview.postMessage("GERGUR_CODE:" + code); } catch (e) { }
          };
          document.addEventListener("click", e => {
            if (!e.isTrusted) return;
            const b = e.target && e.target.closest ? e.target.closest('button, input[type="submit"], input[type="button"], [role="button"]') : null;
            if (!b) return;
            const w = words(b);
            if (!APPLY.test(w) || NEVER.test(w)) return;
            const box = findBox();
            if (box && findApply(box) === b) send(box);
          }, true);
          document.addEventListener("keydown", e => {
            if (!e.isTrusted || e.key !== "Enter" || !e.target || e.target.tagName !== "INPUT") return;
            const box = findBox();
            if (box && e.target === box) send(box);
          }, true);
        } catch (e) { } })()
        """;

    /// <summary>The prefix the watch script posts with.</summary>
    internal const string CodeMessage = "GERGUR_CODE:";

    /// <summary>
    /// Answers a JSON string {coupons, signups}: up to six short texts each from the page that
    /// read as a coupon ("Save $15.00 with coupon", "Apply 20% coupon") or a welcome discount
    /// ("15% off your first order"), and the codes the page prints ("promo code BFF36"). Only
    /// what is shown; at most 60000 bits of text and about 80 ms looked at.
    /// </summary>
    public const string TextsScript = """
        (() => {
          const seen = el => !!el && el.getClientRects().length > 0;
          const coupons = [], signups = [], codes = [], done = new Set();
          // A code the page prints: "promo code BFF36", "use code SAVE10", "coupon code: TAKE20".
          const PRINTED = /\b(?:(?:promo(?:tion(?:al)?)?|coupon|discount|offer|savings)\s*code|(?:use|with|w\/|enter|apply)\s+(?:the\s+)?(?:promo\s+|coupon\s+)?code)\s*:?\s*["'\u201c\u2018]?([A-Za-z0-9][A-Za-z0-9_-]{2,29})/gi;
          const NOT_A_CODE = /^(here|below|above|at|for|and|the|to|on|in|is|required|needed|entered|applied|field|box|checkout|apply|enter|invalid|expired|optional|remove|submit|redeem|details|add|go|clear|terms|only|now|today|online|store|valid|offer|code|codes|promo|coupon)$/i;
          const takeCodes = text => {
            for (const m of text.matchAll(PRINTED)) {
              const c = m[1];
              // As stores print them: capitals with a digit, or capitals of six or more; never a plain word.
              if (NOT_A_CODE.test(c) || c !== c.toUpperCase() || !(/[0-9]/.test(c) || c.length >= 6)) continue;
              if (codes.length < 8 && codes.indexOf(c) < 0) codes.push(c);
            }
          };
          const COUPON = /coupon|promo code|with code|use code/i;
          const OFF = /([0-9]+\s?%|[$\u00a3\u20ac]\s?[0-9][0-9,.]*)\s*(off|discount|savings)|save\s+([0-9]+\s?%|[$\u00a3\u20ac]\s?[0-9])/i;
          const SIGNUP = /first (order|purchase)|sign.?up|subscribe|join|new customer|welcome|newsletter|email.{0,20}(off|discount)/i;
          const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_TEXT);
          // Only bits that could be part of an offer are looked at, so a long page is read to its end.
          const MAYBE = /code|coupon|promo|\boff\b|\bsave|[0-9]\s?%|first (order|purchase)|sign.?up|welcome|subscribe|join|customer|newsletter/i;
          const until = performance.now() + 80;
          for (let n = 0, node; (node = walker.nextNode()) && n < 60000; n++) {
            if ((n & 255) === 0 && performance.now() > until) break;
            const value = node.nodeValue || "";
            if (value.length > 400 || !MAYBE.test(value)) continue;
            const el = node.parentElement;
            // Never a whole block of the page: what holds a bit of offer text is small.
            if (!el || done.has(el) || el.childElementCount > 12 || /^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|BODY|HTML|MAIN)$/.test(el.tagName)) continue;
            done.add(el);
            // Up from an inline bit ("Save <b>$5.00</b> with coupon") to what holds it, never to a block of its own.
            let block = el;
            for (let i = 0; i < 2 && block.parentElement && !/^(BODY|HTML|MAIN)$/.test(block.parentElement.tagName)
                && /^inline/.test(getComputedStyle(block).display) && (block.parentElement.textContent || "").length <= 160; i++) block = block.parentElement;
            const text = (block.textContent || "").replace(/\s+/g, " ").trim();
            if (text.length < 6 || !seen(block)) continue;
            if (/code/i.test(text)) takeCodes(text.slice(0, 400));
            if (text.length > 200) continue;
            if (SIGNUP.test(text) && /[0-9]+\s?%|[$\u00a3\u20ac]\s?[0-9]/.test(text)) { if (signups.length < 6 && signups.indexOf(text) < 0) signups.push(text); }
            else if (COUPON.test(text) && (OFF.test(text) || /[0-9]+\s?%|[$\u00a3\u20ac]\s?[0-9]/.test(text))) { if (coupons.length < 6 && coupons.indexOf(text) < 0) coupons.push(text); }
            if (coupons.length >= 6 && signups.length >= 6 && codes.length >= 8) break;
          }
          return JSON.stringify({ coupons: coupons, signups: signups, codes: codes });
        })()
        """;

    /// <summary>What <see cref="TextsScript"/> answered, cleaned: one line each, cut, at most six of each.</summary>
    public static PageTexts ParseTexts(string? engineAnswer)
    {
        if (Inner(engineAnswer) is not { } root)
            return PageTexts.None;
        using (root)
        {
            List<string> Read(string name)
                => root.RootElement.ValueKind == JsonValueKind.Object && root.RootElement.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => ProductPage.Line(e.GetString(), PageTexts.Longest)).Where(t => t.Length > 0).Distinct().Take(PageTexts.Most).ToList()
                    : [];
            var codes = root.RootElement.ValueKind == JsonValueKind.Object && root.RootElement.TryGetProperty("codes", out var found) && found.ValueKind == JsonValueKind.Array
                ? found.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => GlitchDeals.CleanCode(e.GetString()))
                    .OfType<string>().Distinct().Take(PageTexts.MostCodes).ToList()
                : [];
            return new PageTexts(Read("coupons"), Read("signups")) { Codes = codes };
        }
    }

    /// <summary>What <see cref="LookScript"/> answered, or null when it is not an answer.</summary>
    public static CodeBoxLook? ParseLook(string? engineAnswer)
    {
        if (Inner(engineAnswer) is not { } doc)
            return null;
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            string? total = root.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            string? note = root.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string? value = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new CodeBoxLook(Flag("box"), Flag("apply"), ProductPage.PriceOf(total), Flag("refused"), Flag("applied"))
            {
                Note = ProductPage.Line(note, 300),
                Filled = Flag("filled"),
                Value = GlitchDeals.CleanCode(value),
            };
        }
    }

    /// <summary>A script's plain string answer ("typed", "nobox"), or null.</summary>
    public static string? Said(string? engineAnswer)
    {
        if (string.IsNullOrEmpty(engineAnswer))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(engineAnswer);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The JSON inside the engine's answer (a JSON string holding JSON), or null.</summary>
    private static JsonDocument? Inner(string? engineAnswer)
    {
        if (Said(engineAnswer) is not { } inner)
            return null;
        try
        {
            return JsonDocument.Parse(inner);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The code a page posted (<see cref="WatchScript"/>), cleaned, or null when the message is
    /// not one or the code does not look like a store's.
    /// </summary>
    internal static string? CodeFrom(string message)
        => message.StartsWith(CodeMessage, StringComparison.Ordinal) ? GlitchDeals.CleanCode(message[CodeMessage.Length..]) : null;

    /// <summary>
    /// Whether the page refused the code just typed: it says so near the box, and those words
    /// are not the ones it showed before the code was typed (a message left from the code
    /// before stays on many checkouts), and the total did not go down.
    /// </summary>
    public static bool RefusedNow(CodeBoxLook before, CodeBoxLook after, decimal? total)
        => after.Refused && after.Note != before.Note && !(after.Total < total);

    /// <summary>
    /// Whether the page shows the code just typed as applied: the total went down, or the
    /// area says applied and names that code. Only such a code is ever removed by Try codes.
    /// </summary>
    public static bool Ours(CodeBoxLook after, string code, decimal? total)
        => after.Total < total || after.Applied && after.Note.Contains(code, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why Try codes will not start on this checkout, or null when it can: a box, its Apply, an
    /// order total, and nothing applied or typed in the box already (the person's own code is
    /// never touched).
    /// </summary>
    public static string? WontStart(CodeBoxLook? look) => look switch
    {
        null or { Box: false } => "Could not find the code box on this page.",
        { Apply: false } => "Could not find the code box's own Apply button.",
        { Applied: true } => "A code is applied already. Remove it, then try again.",
        { Filled: true } => "There is a code in the box already. Clear it, then try again.",
        { Total: null } => "Could not find the order total on this page.",
        _ => null,
    };

    /// <summary>What one code did, tried: the total after it, and whether the store refused it.</summary>
    public sealed record Tried(string Code, decimal? Total, bool Refused);

    /// <summary>
    /// The code to keep: the one that brought the total lowest, below <paramref name="before"/>.
    /// Null when none lowered it.
    /// </summary>
    public static Tried? Best(decimal before, IEnumerable<Tried> tried)
        => tried.Where(t => !t.Refused && t.Total is { } total && total < before).OrderBy(t => t.Total).FirstOrDefault();

    /// <summary>Whether the store took a code: true when it lowered the total, false when refused, null when not known.</summary>
    public static bool? Worked(decimal? before, Tried tried)
        => tried.Refused ? false : before is { } b && tried.Total is { } after ? after < b ? true : (bool?)null : null;
}
