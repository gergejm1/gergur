using Gergur.Shopping;
using Gergur.Tabs;

namespace Gergur.UI;

/// <summary>
/// Codes at a store's checkout (see "Price check" in CLAUDE.md, asked for 2026-11-16): Try
/// codes, which types Glitch Deals' best few codes into the checkout's own code box one at a
/// time on the person's click, reads the total after each and keeps the cheapest; the codes
/// the person applies there themselves, kept in Glitch Deals' list of their codes; and which
/// of their own accounts they used for a store's welcome discount. All of it stays on this
/// computer. Nothing here ever places an order (<see cref="Shopping.Checkout"/>).
/// </summary>
public sealed partial class MainForm
{
    /// <summary>How long a page is given to answer a code, and how often it is looked at meanwhile.</summary>
    internal static readonly TimeSpan CodeWait = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan CodeLook = TimeSpan.FromMilliseconds(500);

    /// <summary>Under this long and the total has not changed, a code is still given time.</summary>
    internal static readonly TimeSpan CodeQuiet = TimeSpan.FromSeconds(4);

    private static async Task<CodeBoxLook?> LookAtCheckoutAsync(Tab tab)
        => Shopping.Checkout.ParseLook(await tab.HearAsync(Shopping.Checkout.LookScript, TimeSpan.FromSeconds(3)));

    /// <summary>
    /// Waits for the page to answer a code typed after <paramref name="prior"/> was read:
    /// until it refuses it with words it did not show before, or the total changes from
    /// <paramref name="total"/> (looked at once more to let it settle), or <see cref="CodeQuiet"/>
    /// passes with no change, <see cref="CodeWait"/> at most. Null when the page stopped answering.
    /// </summary>
    private async Task<CodeBoxLook?> AnswerToCodeAsync(PriceState state, CodeBoxLook prior, decimal? total)
    {
        var started = DateTime.UtcNow;
        CodeBoxLook? last = null;
        while (DateTime.UtcNow - started < CodeWait)
        {
            await Task.Delay(CodeLook);
            if (!Current(state))
                return null;
            last = await LookAtCheckoutAsync(state.Tab);
            if (last is null)
                continue;
            if (Shopping.Checkout.RefusedNow(prior, last, total) || last.Total is { } now && now != total)
            {
                await Task.Delay(CodeLook);
                return Current(state) ? await LookAtCheckoutAsync(state.Tab) ?? last : null;
            }
            if (DateTime.UtcNow - started >= CodeQuiet)
                return last;
        }
        return last;
    }

    /// <summary>After pressing Remove: waits until the total is back to <paramref name="total"/>, <see cref="CodeWait"/> at most. Whether it came back.</summary>
    private async Task<bool> BackToAsync(PriceState state, decimal total)
    {
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < CodeWait)
        {
            await Task.Delay(CodeLook);
            if (!Current(state))
                return false;
            if (await LookAtCheckoutAsync(state.Tab) is { Total: { } now } && now == total)
                return true;
        }
        return false;
    }

    /// <summary>Whether Try codes may go on: the page is still the one, and still the tab in front.</summary>
    private bool StillTrying(PriceState state) => Current(state) && Tabs?.ActiveTab == state.Tab;

    /// <summary>
    /// Try codes: each of Glitch Deals' codes for this store typed into the checkout's code
    /// box and applied with its own Apply button, the total read after each, and the one that
    /// brought it lowest put back at the end. It will not start when a code is applied or typed
    /// already (<see cref="Shopping.Checkout.WontStart"/>); it removes only a code it typed and the
    /// page shows applied (<see cref="Shopping.Checkout.Ours"/>); it stops when the page changes,
    /// another tab is put in front, or the total moves by itself. Each code's result is noted in
    /// Glitch Deals (took it, refused it) so a refused one is not tried again.
    /// </summary>
    private async Task TryCodesAsync(PriceState state)
    {
        if (_session is not { } session || state.Trying || !state.Checkout || !StillTrying(state)
            || LocalCodes(state, state.Answer ?? PriceAnswer.Empty).TryCodes is not { Count: > 0 } codes)
            return;
        state.Trying = true;
        state.TryGood = false;
        state.TryLine = "Looking at the checkout...";
        ShowPrice(state);
        var tried = new List<Shopping.Checkout.Tried>();
        decimal? before = null;
        try
        {
            var first = await LookAtCheckoutAsync(state.Tab);
            if (!StillTrying(state))
            {
                state.TryLine = null;
                return;
            }
            if (Shopping.Checkout.WontStart(first) is { } why)
            {
                state.TryLine = why;
                return;
            }
            before = first!.Total!.Value;
            string? applied = null;   // the code of ours the page shows applied now
            string? stopped = null;
            for (int i = 0; i < codes.Count && stopped is null; i++)
            {
                string code = codes[i];
                state.TryLine = $"Trying {code} ({i + 1} of {codes.Count})...";
                ShowPrice(state);
                var (answer, why2) = await ApplyCodeAsync(state, code, applied, before.Value);
                if (answer is null)
                {
                    stopped = why2;
                    break;
                }
                bool refused = answer.Value.Refused;
                state.LastTyped = code;
                if (refused)
                    Shopping.CopiedCodes.NoteRefused(state.Tab.Profile, state.Url, code);
                tried.Add(new Shopping.Checkout.Tried(code, answer.Value.Look.Total, refused));
                applied = !refused && Shopping.Checkout.Ours(answer.Value.Look, code, before) ? code : null;
            }
            var best = Shopping.Checkout.Best(before.Value, tried);
            // Stopped with a code of ours still on: say so, so the person can take it off.
            string? result = stopped is not null && applied is not null ? $"{stopped} {applied} is still applied; remove it if you do not want it." : stopped;
            if (best is not null && applied != best.Code && stopped is null)
            {
                state.TryLine = $"Putting {best.Code} back...";
                ShowPrice(state);
                var (back, _) = await ApplyCodeAsync(state, best.Code, applied, before.Value);
                if (back is null || back.Value.Look.Total != best.Total)
                    result = $"{best.Code} took most off, but it could not be put back. Apply it yourself: {best.Code}.";
            }
            else if (best is null && applied is not null && stopped is null && StillTrying(state))
            {
                // Only while the page still shows it as the one typed, as before every Remove.
                if (await LookAtCheckoutAsync(state.Tab) is { } now && StillTrying(state) && now.Note.Contains(applied, StringComparison.OrdinalIgnoreCase))
                    await state.Tab.HearAsync(Shopping.Checkout.RemoveScript, TimeSpan.FromSeconds(3));
            }
            if (!Current(state))
                return;
            state.TryGood = best is not null && result is null;
            state.TryLine = result ?? (best is not null
                ? $"{best.Code} took {PriceText.Money(before - best.Total, null)} off. It is applied."
                : $"None of the {tried.Count} code{(tried.Count == 1 ? "" : "s")} lowered the total.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: trying codes failed: {ex.GetType().Name}");
            state.TryLine = "Trying codes stopped: the page did not answer.";
        }
        finally
        {
            state.Trying = false;
            if (Current(state))
                ShowPrice(state);
            // What each code did, so a refused one is not tried again; then the panel's lists.
            var results = tried.Select(t => (t.Code, Worked: Shopping.Checkout.Worked(before, t))).Where(r => r.Worked is not null).ToList();
            if (results.Count > 0)
                _ = NoteCodesAsync(session, state, results);
        }
    }

    /// <summary>
    /// One code typed in and applied, the code of ours applied before (<paramref name="applied"/>)
    /// removed first and the total let come back to <paramref name="total"/>; then the page's
    /// answer and whether it refused the code. Null with the reason when it could not be done.
    /// </summary>
    private async Task<((CodeBoxLook Look, bool Refused)? Answer, string? Why)> ApplyCodeAsync(PriceState state, string code, string? applied, decimal total)
    {
        if (applied is not null)
        {
            // Only a code the page still shows as the one typed is removed.
            var now = await LookAtCheckoutAsync(state.Tab);
            if (!StillTrying(state))
                return (null, StoppedLine(state));
            if (now is null || !now.Note.Contains(applied, StringComparison.OrdinalIgnoreCase))
                return (null, "The checkout changed while trying codes, so it stopped.");
            await state.Tab.HearAsync(Shopping.Checkout.RemoveScript, TimeSpan.FromSeconds(3));
            if (!await BackToAsync(state, total))
                return (null, StillTrying(state) ? $"{applied} could not be taken off, so it stopped." : StoppedLine(state));
        }
        var prior = await LookAtCheckoutAsync(state.Tab);
        if (!StillTrying(state))
            return (null, StoppedLine(state));
        // Moved by itself (the cart changed, a code the person applied): stop rather than misread.
        if (prior is null || prior.Total != total)
            return (null, "The total changed while trying codes, so it stopped.");
        string? said = Shopping.Checkout.Said(await state.Tab.HearAsync(Shopping.Checkout.TypeScript(code), TimeSpan.FromSeconds(3)));
        if (said == "nobox" && StillTrying(state))
        {
            // Some checkouts hide the box again for a moment after a code is removed.
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            if (!StillTrying(state))
                return (null, StoppedLine(state));
            said = Shopping.Checkout.Said(await state.Tab.HearAsync(Shopping.Checkout.TypeScript(code), TimeSpan.FromSeconds(3)));
        }
        if (!StillTrying(state))
            return (null, StoppedLine(state));
        if (said != "typed")
            return (null, "The code box went away, so it stopped.");
        var answer = await AnswerToCodeAsync(state, prior, total);
        if (answer is null)
            return (null, StoppedLine(state));
        return ((answer, Shopping.Checkout.RefusedNow(prior, answer, total)), null);
    }

    /// <summary>
    /// One code, clicked in the panel at a checkout: typed into the checkout's code box and
    /// applied with its own Apply button, under every rule Try codes keeps (<see cref="Shopping.Checkout.WontStart"/>:
    /// never over a code applied or typed already), and the panel says what the store made of it.
    /// The result is noted in Glitch Deals like Try codes'.
    /// </summary>
    private async Task ApplyOneCodeAsync(PriceState state, string code)
    {
        if (_session is not { } session || state.Trying || !state.Checkout || !StillTrying(state) || GlitchDeals.CleanCode(code) is not { } clean)
            return;
        state.Trying = true;
        state.TryGood = false;
        state.TryLine = $"Putting in {clean}...";
        // Always on the clipboard too, so it can be pasted by hand whatever the page makes of it.
        CopyQuietly(clean);
        ShowPrice(state);
        bool? worked = null;
        decimal? before = null;
        try
        {
            var first = await LookAtCheckoutAsync(state.Tab);
            if (!StillTrying(state))
            {
                state.TryLine = null;
                return;
            }
            // A code this panel typed and the store did not take may still sit in the box: typing
            // over it is fine. Anything else in the box is the person's and is left alone.
            if (first is { Filled: true, Applied: false } && first.Value is { } inBox && inBox == state.LastTyped)
                first = first with { Filled = false };
            if (Shopping.Checkout.WontStart(first) is { } why)
            {
                state.TryLine = why + $" {clean} is copied: paste it in yourself.";
                return;
            }
            before = first!.Total!.Value;
            state.LastTyped = clean;
            var (answer, stopped) = await ApplyCodeAsync(state, clean, null, before.Value);
            if (answer is null)
            {
                state.TryLine = stopped;
                return;
            }
            var look = answer.Value.Look;
            if (look.Total < before)
            {
                worked = true;
                state.TryGood = true;
                state.TryLine = $"{clean} took {PriceText.Money(before - look.Total, null)} off. It is applied.";
            }
            else if (answer.Value.Refused)
            {
                worked = false;
                Shopping.CopiedCodes.NoteRefused(state.Tab.Profile, state.Url, clean);
                state.TryLine = $"The store refused {clean}.";
            }
            else
            {
                state.TryLine = $"{clean} is in, but the total did not change.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: applying a code failed: {ex.GetType().Name}");
            state.TryLine = "The code could not be put in: the page did not answer.";
        }
        finally
        {
            state.Trying = false;
            if (Current(state))
                ShowPrice(state);
            if (worked is not null)
                _ = NoteCodesAsync(session, state, [(clean, worked)]);
        }
    }

    private static void CopyQuietly(string code)
    {
        try
        {
            Clipboard.SetText(code);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    private string StoppedLine(PriceState state)
        => Current(state) ? "Stopped: another tab was put in front." : "Stopped: the page changed.";

    private async Task NoteCodesAsync(Gergur.App.AppSession session, PriceState state, List<(string Code, bool? Worked)> results)
    {
        try
        {
            foreach (var (code, worked) in results)
                await Task.Run(() => session.Deals.RecordCodeAsync(state.Url, code, worked));
            if (Current(state))
                await LookUpAgainAsync(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: codes could not be noted: {ex.GetType().Name}");
        }
    }

    // Codes the person applied, one note at a time per tab and each code once in a while: any
    // page can post the message, and as often as it likes.
    private readonly HashSet<Tab> _codeNoting = new();
    private readonly Dictionary<(Tab, string), DateTime> _codeNoted = new();

    /// <summary>How long the same code applied on the same tab is noted once.</summary>
    internal static readonly TimeSpan CodeNotedAgain = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The person applied a code at a checkout in this window: kept in Glitch Deals' list of
    /// their codes for that store, with whether the store took it (the total before and a few
    /// seconds after; refused when the page says so). Only in the person's own tabs of the
    /// person's window, while the price check is on, at a shop's address, never while Try
    /// codes runs there, one at a time per tab and each code at most once in 30 seconds.
    /// </summary>
    private async void OnCodeApplied(Tab tab, string url, string code)
    {
        try
        {
            if (_session is not { } session || !_priceShown || !Readable(tab) || !IsShopAddress(url) || !SamePage(tab.Url, url))
                return;
            if (_prices.TryGetValue(tab, out var known) && known.Trying)
                return;
            var now = DateTime.UtcNow;
            foreach (var old in _codeNoted.Where(e => now - e.Value > CodeNotedAgain).Select(e => e.Key).ToList())
                _codeNoted.Remove(old);
            if (_codeNoting.Contains(tab) || _codeNoted.ContainsKey((tab, code)))
                return;
            _codeNoting.Add(tab);
            _codeNoted[(tab, code)] = now;
            try
            {
                var before = await LookAtCheckoutAsync(tab);
                await Task.Delay(CodeQuiet);
                if (_closing || IsDisposed || !SamePage(tab.Url, url) || !Readable(tab))
                    return;
                // Try codes started meanwhile: what the page shows now is its, not the person's.
                if (_prices.TryGetValue(tab, out var trying) && trying.Trying)
                    return;
                var after = await LookAtCheckoutAsync(tab);
                bool? worked = after is null || before is null ? null
                    : after.Total < before.Total ? true
                    : Shopping.Checkout.RefusedNow(before, after, before.Total) ? false
                    : null;
                await Task.Run(() => session.Deals.RecordCodeAsync(url, code, worked));
                if (_prices.TryGetValue(tab, out var state) && Current(state))
                    await LookUpAgainAsync(state);
            }
            finally
            {
                _codeNoting.Remove(tab);
            }
        }
        catch (Exception ex)
        {
            // Async void: nothing may leave it.
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: a code applied could not be noted: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Asks which of the person's own accounts they used for this store's welcome discount, and
    /// notes it in Glitch Deals (signups.json on this computer). It signs up for nothing.
    /// </summary>
    private void NoteSignupAccount()
    {
        if (_session is not { } session || Tabs?.ActiveTab is not { } tab || !_prices.TryGetValue(tab, out var state) || !Current(state))
            return;
        _pricePanel?.Dismiss();
        string? last = state.Answer?.YourSignups?.FirstOrDefault()?.Account;
        string? account = PromptBox.Ask(this, "Welcome offer",
            "Which of your accounts did you use for this store's first-order discount? An email address or a name. Kept only on this computer.", last);
        if (string.IsNullOrWhiteSpace(account) || !Current(state))
            return;
        _ = NoteSignupAsync(session, state, account);
    }

    private async Task NoteSignupAsync(Gergur.App.AppSession session, PriceState state, string account)
    {
        try
        {
            await Task.Run(() => session.Deals.RecordSignupAsync(state.Url, account, worked: null));
            if (Current(state))
                await LookUpAgainAsync(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Gergur.Diagnostics.DebugLog.WriteAlways($"price check: an account could not be noted: {ex.GetType().Name}");
        }
    }
}
