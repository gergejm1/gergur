using Gergur.App;
using Gergur.Blocking;
using Gergur.Diagnostics;

namespace Gergur.Tabs;

/// <summary>Ordered tab list, active-tab tracking, create/close/activate/cycle.</summary>
public sealed class TabManager
{
    private readonly List<Tab> _tabs = new();
    private readonly Stack<TabSnapshot> _recentlyClosed = new();

    public BrowserEnvironment Env { get; }
    public Control Host { get; }
    public RequestBlocker Blocker { get; }

    /// <summary>The tabs on the strip.</summary>
    public IReadOnlyList<Tab> Tabs => _tabs;

    // Tabs the person took off the strip, to listen to from the now-playing panel.
    private readonly List<Tab> _tuckedAway = new();

    /// <summary>The tabs the person took off the strip.</summary>
    internal IReadOnlyList<Tab> TuckedAway => _tuckedAway;

    /// <summary>Every tab of the person's in this window: the strip's, then those tucked away.</summary>
    internal IReadOnlyList<Tab> AllTabs => _tuckedAway.Count == 0 ? _tabs : [.. _tabs, .. _tuckedAway];

    /// <summary>
    /// Whether the window these tabs are in is an agent's. Asked as each tab's view is
    /// built: an agent's tabs answer page dialogs themselves rather than showing them
    /// (<see cref="Tab.RecentDialogs"/>), since a dialog from a hidden window would come up
    /// on the person's screen. Set by the window.
    /// </summary>
    public Func<bool> IsAgentWindow { get; set; } = () => false;

    /// <summary>Whether this window is an agent's the person cannot see, so its tabs make no sound. See Tab.SilencedByWindow.</summary>
    public Func<bool> IsHiddenWindow { get; set; } = () => false;
    public Tab? ActiveTab { get; private set; }

    /// <summary>Anything the chrome shows changed: list, order, active tab, or a tab's title/state.</summary>
    public event EventHandler? Changed;
    /// <summary>A brand-new tab exists; MainForm wires its per-tab events here.</summary>
    public event EventHandler<Tab>? TabCreated;
    public event EventHandler? LastTabClosed;

    public TabManager(BrowserEnvironment env, Control host, RequestBlocker blocker)
    {
        Env = env;
        Host = host;
        Blocker = blocker;
    }

    /// <param name="profile">The browser profile it is in, the empty string for the default one.</param>
    public async Task<Tab> CreateTabAsync(string? url, bool activate = true, string profile = "")
    {
        var tab = new Tab(this, profile);
        RegisterTab(tab);
        string urlAtStart = tab.Url;
        if (activate)
            await ActivateAsync(tab);
        // Decided here, after the build, on the UI thread: a navigation asked for during it is
        // either already applied (Url moved) or still held (DeferredNavigation), and either way
        // it is the person's and the home page must not follow it. This relies on that being
        // true at this point, which it is while both continuations run on the UI thread.
        if (!string.IsNullOrEmpty(url) && ShouldOpenInitialUrl(urlAtStart, tab.Url, tab.DeferredNavigation))
            await tab.NavigateAsync(url);
        RaiseChanged();
        return tab;
    }

    /// <summary>
    /// Whether a new tab is still to be sent where it was made for. Not when the person typed
    /// somewhere while its view was being built: its address bar takes the keyboard at once now,
    /// and the home page navigation that followed the build then overwrote what they had asked for.
    /// </summary>
    /// <param name="urlAtStart">The tab's address when it was made.</param>
    /// <param name="urlNow">Its address after the wait.</param>
    /// <param name="pendingNavigation">A navigation asked for during the build and not yet applied.</param>
    internal static bool ShouldOpenInitialUrl(string urlAtStart, string urlNow, string? pendingNavigation)
        => pendingNavigation is null && urlNow == urlAtStart;

    /// <summary>
    /// The profile a tab coming back is put in (<see cref="Data.ProfileStore.Resolve"/>): one
    /// deleted since goes to the default profile. Set by the window.
    /// </summary>
    public Func<string, string> ResolveProfile { get; set; } = profile => profile;

    /// <summary>Restored session tab: stays a Discarded snapshot (zero processes) until clicked.</summary>
    public Tab AddSnapshotTab(TabSnapshot snapshot)
    {
        var tab = new Tab(this, snapshot with { Profile = ResolveProfile(snapshot.Profile) });
        RegisterTab(tab);
        RaiseChanged();
        return tab;
    }

    /// <summary>
    /// window.open target: an activated tab whose navigation the opener drives. In the
    /// opener's profile, so a sign-in popup signs in to the account the page is in, and
    /// because the engine hands the popup the opener's session.
    /// </summary>
    internal async Task<Tab> CreatePopupTabAsync(Tab? opener = null)
    {
        var tab = await CreateTabAsync(url: null, activate: true, profile: opener?.Profile ?? "");
        tab.Opener = opener;
        return tab;
    }

    // Tabs taken out of the strip whose view is kept alive for downloads still under way,
    // with how many of those each is waiting on.
    private readonly Dictionary<Tab, int> _setAside = new();

    /// <summary>
    /// Takes a tab out of the strip without closing its view until <paramref name="until"/>
    /// finishes, and puts the tab that opened it back in front. For a link that opens a new
    /// window only to start a download: the new tab stayed behind empty, in front of the
    /// page the person had been on. Its view is kept rather than disposed because it is
    /// the one the download belongs to, and whether closing it would cancel the download
    /// is not something to find out with somebody's file.
    ///
    /// Called again for a tab already set aside, it waits for that download too: the view
    /// is closed only once every download it started has ended. Its handlers stay wired
    /// for the same reason, so a second download from it is tracked like the first rather
    /// than started with nobody listening.
    ///
    /// Left alone when it is the window's only tab, since taking it away would close the
    /// window and the view with it.
    /// </summary>
    internal async Task SetAsideAsync(Tab tab, Task until)
    {
        if (_setAside.TryGetValue(tab, out int waiting))
        {
            _setAside[tab] = waiting + 1;
            DisposeWhenDone(tab, until);
            return;
        }
        int index = _tabs.IndexOf(tab);
        if (index < 0 || _tabs.Count == 1)
            return;
        var back = tab.Opener is { } opener && _tabs.Contains(opener) ? opener : null;
        _tabs.RemoveAt(index);
        _setAside[tab] = 1;
        bool wasActive = ActiveTab == tab;
        if (wasActive)
            ActiveTab = null;
        if (_shown == tab)
            _shown = null;
        tab.Deactivate();
        if (wasActive)
            await ActivateAsync(back ?? _tabs[Math.Min(index, _tabs.Count - 1)]);
        else
            RaiseChanged();
        DisposeWhenDone(tab, until);
    }

    /// <summary>
    /// Takes a tab off the strip and keeps it playing, for a playlist listened to from the
    /// now-playing panel. Its page goes on as in any tab behind another. Nothing else sees it
    /// as a tab: Ctrl+Tab, the strip and agents' lists do not. It is saved with the session, as
    /// an ordinary tab, so hiding one can never lose it. The window is never left with an empty
    /// strip: a new tab comes up when this was the only one.
    /// </summary>
    internal async Task TuckAwayAsync(Tab tab)
    {
        if (!_tabs.Contains(tab))
            return;
        if (_tabs.Count == 1)
            await CreateTabAsync(HomePage.Url);
        int index = _tabs.IndexOf(tab);
        if (index < 0)
            return;
        _tabs.RemoveAt(index);
        _tuckedAway.Add(tab);
        tab.TuckedAway = true;
        bool wasActive = ActiveTab == tab;
        if (wasActive)
            ActiveTab = null;
        if (_shown == tab)
            _shown = null;
        tab.Deactivate();
        if (wasActive)
            await ActivateAsync(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else
            RaiseChanged();
    }

    /// <summary>Puts a tucked away tab back on the strip, last, and in front.</summary>
    internal async Task BringBackAsync(Tab tab)
    {
        if (!_tuckedAway.Remove(tab))
            return;
        tab.TuckedAway = false;
        _tabs.Add(tab);
        await ActivateAsync(tab);
    }

    /// <summary>Whether this tab is out of the strip, waiting on a download.</summary>
    internal bool IsSetAside(Tab tab) => _setAside.ContainsKey(tab);

    private void DisposeWhenDone(Tab tab, Task until)
    {
        var here = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();
        _ = until.ContinueWith(
            _ =>
            {
                if (!_setAside.TryGetValue(tab, out int waiting))
                    return;
                if (waiting > 1)
                {
                    _setAside[tab] = waiting - 1;
                    return;
                }
                _setAside.Remove(tab);
                tab.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            here);
    }

    /// <summary>How many tabs are out of the strip but not yet closed. For tests.</summary>
    internal int SetAsideCount => _setAside.Count;

    /// <summary>
    /// The window was hidden or shown: every tab it holds sets its sound to match, the ones
    /// set aside for a download included, since their pages are still live and can still play.
    /// One tab failing does not stop the rest, nor the window being shown: this runs inside
    /// ShowToPerson and SendBackToAgent.
    /// </summary>
    internal void RefreshSound()
    {
        foreach (var tab in _tabs.Concat(_setAside.Keys).Concat(_tuckedAway))
        {
            try
            {
                tab.RefreshSound();
            }
            catch (Exception ex)
            {
                DebugLog.Write($"a tab's sound could not follow its window: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void RegisterTab(Tab tab)
    {
        DebugLog.Write($"RegisterTab url={tab.Url} count_after={_tabs.Count + 1}");
        _tabs.Add(tab);
        tab.Updated += (_, _) => RaiseChanged();
        TabCreated?.Invoke(this, tab);
    }

    public async Task ActivateAsync(Tab tab)
    {
        DebugLog.Write($"ActivateAsync url={tab.Url} inList={_tabs.Contains(tab)}");
        if (!_tabs.Contains(tab))
            return;
        var previous = ActiveTab;
        ActiveTab = tab;
        Diagnostics.Breadcrumbs.Note($"switching from {previous?.Id ?? "none"} to {tab.Id}");
        // Said now, not when the tab has been built. The strip and the address bar follow the
        // active tab, and a new tab or a discarded one takes seconds to get a view on a busy
        // machine: until then the address bar kept showing the tab before, and the new tab
        // looked like it had inherited its address.
        RaiseChanged();
        await tab.ActivateAsync(); // show new first, then hide old: no blank flash
        if (ActiveTab == tab)
        {
            // The tab whose view is on screen, which is not always the one in front when this
            // began: a slow wake overtaken by another click leaves the tab before it showing.
            var toHide = TabToHide(ActiveTab, tab, _shown);
            _shown = tab.State == TabState.Active ? tab : null;
            toHide?.Deactivate();
        }
        RaiseChanged();
    }

    // The tab whose view is showing in this window, or null when none is. Set when an activation
    // finishes and finds itself the newest. Not "the tab in front when it began": B clicked and
    // slow, then C clicked, records B, while A is the view actually on screen, and A was never
    // hidden. And not a sweep that hides every other tab, which would restart the sleep timer of
    // all of them at every switch.
    private Tab? _shown;

    /// <summary>
    /// The tab an activation hides when it finishes: the one showing, and only when this
    /// activation is still the newest. A slow wake that finishes after the person has moved on
    /// hides nothing (B was clicked and is still building, A is clicked back, B arrives: A, the
    /// active tab, must stay), and the newest one hides whatever was showing, not whatever it
    /// remembers being in front.
    /// </summary>
    /// <param name="active">The active tab now, after the wait.</param>
    /// <param name="activated">The tab this activation was for.</param>
    /// <param name="shown">The tab whose view is showing.</param>
    internal static Tab? TabToHide(Tab? active, Tab activated, Tab? shown)
        => active == activated && shown is not null && shown != activated ? shown : null;

    public async Task ReactivateAsync(Tab tab)
    {
        if (_tabs.Contains(tab) && ActiveTab == tab)
            await ActivateAsync(tab);
    }

    public Task CloseTabAsync(Tab tab) => RemoveAndDisposeAsync(tab, remember: true, activateInstead: null);

    /// <summary>
    /// Opens a tab on somebody else's behalf, an agent's, and takes it away again if its
    /// page could not start. Returns the tab, or null when it was taken away.
    ///
    /// Taken away without a trace. Closing it the ordinary way left two: the person's
    /// status bar said a tab that no longer existed could not start, and for a tab opened
    /// in front the tab that came forward was whichever sat next to it rather than the one
    /// they had been reading. It is also kept off their Ctrl+Shift+T stack on purpose.
    /// Today it could not reach it anyway, because a tab whose page never started never
    /// recorded a url and about:blank is not remembered, but that is a side effect of
    /// NavigateAsync rather than a decision, and this should not depend on it.
    /// </summary>
    internal async Task<Tab?> OpenOrDiscardAsync(string url, bool activate, bool muted = false, string profile = "")
    {
        var previous = ActiveTab;
        var tab = new Tab(this, profile) { ReportsBuildFailure = false };
        // Before the view exists, which is the only point early enough for a page that plays
        // the moment it loads.
        if (muted)
            tab.IsMuted = true;
        bool kept = false;
        try
        {
            RegisterTab(tab);
            if (activate)
                await ActivateAsync(tab);
            await tab.NavigateAsync(url);
            kept = tab.HasView;
        }
        finally
        {
            // Quiet only for the trial, whatever happens to it. A kept tab that stayed
            // quiet would go blank without a word the next time its view could not be
            // rebuilt, which is the silence the failure message exists to end.
            tab.ReportsBuildFailure = true;
        }
        if (kept)
        {
            RaiseChanged();
            return tab;
        }
        await RemoveAndDisposeAsync(tab, remember: false, activateInstead: previous);
        return null;
    }

    private async Task RemoveAndDisposeAsync(Tab tab, bool remember, Tab? activateInstead)
    {
        DebugLog.Write($"CloseTabAsync url={tab.Url}\n{Environment.StackTrace}");
        if (_tuckedAway.Remove(tab))
        {
            if (remember && !HomePage.IsHome(tab.Url))
                _recentlyClosed.Push(new TabSnapshot(tab.Url, tab.Title, tab.Profile));
            tab.Dispose();
            ForgetOpener(tab);
            RaiseChanged();
            return;
        }
        int index = _tabs.IndexOf(tab);
        if (index < 0)
            return;
        _tabs.RemoveAt(index);
        if (remember && !HomePage.IsHome(tab.Url))
            _recentlyClosed.Push(new TabSnapshot(tab.Url, tab.Title, tab.Profile));
        bool wasActive = ActiveTab == tab;
        if (wasActive)
            ActiveTab = null;
        // Read before it is disposed, which forgets it. A popup that closes itself, a
        // sign-in window once the account is chosen, goes back to the page that opened it
        // rather than to whichever tab sat next to it.
        var opener = tab.Opener;
        if (_shown == tab)
            _shown = null;
        tab.Dispose();
        // Popups it opened stop pointing at it, or a closed tab stays reachable from each.
        ForgetOpener(tab);

        // The music tucked away goes on: closing the last tab on the strip is not closing it.
        if (_tabs.Count == 0 && _tuckedAway.Count > 0)
        {
            await CreateTabAsync(HomePage.Url);
            return;
        }
        if (_tabs.Count == 0)
        {
            RaiseChanged();
            LastTabClosed?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (wasActive)
        {
            var next = activateInstead is not null && _tabs.Contains(activateInstead)
                ? activateInstead
                : opener is not null && _tabs.Contains(opener)
                    ? opener
                    : _tabs[Math.Min(index, _tabs.Count - 1)];
            await ActivateAsync(next);
        }
        else
            RaiseChanged();
    }

    private void ForgetOpener(Tab tab)
    {
        foreach (var other in _tabs.Concat(_setAside.Keys).Concat(_tuckedAway))
        {
            if (other.Opener == tab)
                other.Opener = null;
        }
    }

    /// <summary>How many closed tabs Ctrl+Shift+T can bring back.</summary>
    internal int RecentlyClosedCount => _recentlyClosed.Count;

    /// <summary>
    /// Removes a tab without disposing it: it is moving to another window. The caller
    /// must hand it to a new manager, or the live WebView leaks with no strip showing it.
    /// </summary>
    internal async Task ReleaseAsync(Tab tab)
    {
        int index = _tabs.IndexOf(tab);
        if (index < 0)
            return;
        _tabs.RemoveAt(index);
        if (_shown == tab)
            _shown = null;
        // Leaving this window: popups here stop pointing at it, and it at its opener here.
        ForgetOpener(tab);
        tab.Opener = null;
        tab.DetachOwnerHandlers();
        bool wasActive = ActiveTab == tab;
        if (wasActive)
            ActiveTab = null;
        if (wasActive && _tabs.Count > 0)
            await ActivateAsync(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else
            RaiseChanged();
    }

    /// <summary>Takes over a tab another window released, live WebView and all.</summary>
    internal void Adopt(Tab tab)
    {
        tab.TransferTo(this);
        RegisterTab(tab); // re-wires Updated, and TabCreated re-wires the window's handlers
        RaiseChanged();
    }

    /// <summary>Reorders a tab (drag-to-reorder). Keeps the same tab active.</summary>
    public void MoveTab(int from, int to)
    {
        if (from < 0 || from >= _tabs.Count || to < 0 || to >= _tabs.Count || from == to)
            return;
        var tab = _tabs[from];
        _tabs.RemoveAt(from);
        _tabs.Insert(to, tab);
        RaiseChanged();
    }

    public async Task ActivateNextAsync(int direction)
    {
        if (_tabs.Count < 2 || ActiveTab is null)
            return;
        int index = (_tabs.IndexOf(ActiveTab) + direction + _tabs.Count) % _tabs.Count;
        await ActivateAsync(_tabs[index]);
    }

    /// <summary>Ctrl+1..8 → that tab; Ctrl+9 → pass -1 for the last tab (browser convention).</summary>
    public async Task ActivateIndexAsync(int index)
    {
        if (_tabs.Count == 0)
            return;
        if (index < 0 || index >= _tabs.Count)
            index = _tabs.Count - 1;
        await ActivateAsync(_tabs[index]);
    }

    public async Task ReopenClosedAsync()
    {
        if (_recentlyClosed.Count == 0)
            return;
        var snapshot = _recentlyClosed.Pop();
        var tab = AddSnapshotTab(snapshot);
        await ActivateAsync(tab);
    }

    public void DisposeAll()
    {
        foreach (var tab in _tabs)
            tab.Dispose();
        _tabs.Clear();
        // The window is going, so whatever they were kept for goes with it.
        foreach (var tab in _setAside.Keys)
            tab.Dispose();
        _setAside.Clear();
        foreach (var tab in _tuckedAway)
            tab.Dispose();
        _tuckedAway.Clear();
        _shown = null;
        ActiveTab = null;
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
