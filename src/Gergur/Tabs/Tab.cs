using System.Text.Json;
using Gergur.App;
using Gergur.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Gergur.Tabs;

/// <summary>
/// One tab. Owns either a live WebView2 control or, when discarded, only its
/// url/title/favicon. All WebView2 access funnels through this class: raw API
/// calls silently resume suspended tabs and would wake a tab that is meant to be left alone.
/// </summary>
public sealed class Tab : ITabHandle, IDisposable, Music.IHearingTab
{
    private TabManager _owner; // reassigned when the tab is torn off into another window
    private WebView2? _webView;
    private Task? _ensureLiveTask;
    private bool _lowMemoryApplied;
    private bool _disposed;

    private static int _nextId;

    /// <summary>
    /// A name for this tab that does not move. An index is a position, and positions
    /// shift the moment a tab opens, closes or is torn into another window, so an agent
    /// holding one ends up acting on whatever slid into that slot: the wrong page
    /// navigated away from, typed into, or closed. This is handed out once and stays
    /// with the tab wherever it goes, for as long as the browser is running.
    /// </summary>
    public string Id { get; } = "t" + Interlocked.Increment(ref _nextId);

    /// <summary>
    /// The agent that opened this tab, for the badge on the tab strip, or null for a tab of
    /// the person's. Cleared when the person takes it over by going somewhere in it.
    /// </summary>
    internal string? AgentName { get; set; }

    public TabState State
    {
        get => _state;
        private set
        {
            var was = _state;
            _state = value;
            // Waking up: settings that changed while it slept were held back, and land
            // now. Not when it went from asleep to discarded: a rebuilt view reads the
            // current settings anyway.
            if (was == TabState.Suspended && value != TabState.Suspended && _settingsWhileAsleep is { } held)
            {
                _settingsWhileAsleep = null;
                if (value != TabState.Discarded)
                    _ = ApplySettingsLiveAsync(held);
            }
        }
    }

    private TabState _state = TabState.Discarded;

    /// <summary>
    /// Whether this tab has ever been on screen. A view created hidden has painted
    /// nothing, so capturing it returns a blank image rather than failing, which is a
    /// blank png served as a perfectly good 200. State alone does not answer this: a tab
    /// opened in the background is Hidden and has never rendered, and so is a tab that was
    /// on screen a moment ago and has plenty to show.
    /// </summary>
    public bool HasRendered { get; private set; }
    public DateTime LastActiveUtc { get; private set; } = DateTime.UtcNow;
    /// <summary>
    /// The address, never with Glitch Deals' token: its full search page is opened with the
    /// token in the fragment, and everything that keeps or reports an address (the saved
    /// session, reopen closed tab, /tabs, the history) reads it from here.
    /// </summary>
    public string Url { get => _url; private set => _url = Shopping.GlitchDeals.WithoutToken(value); }
    private string _url = "about:blank";
    public string Title { get; private set; } = "New tab";
    public Image? Favicon { get; private set; }

    private readonly List<string> _recentErrors = new();
    /// <summary>Page problems (JS errors, failed loads) surfaced on this tab's current page.</summary>
    public IReadOnlyList<string> RecentErrors => _recentErrors;
    public int ErrorCount => _recentErrors.Count;

    // Injected at document creation: forwards JS errors and console.error to the host,
    // so page problems show in the chrome instead of hiding in the console.
    private const string ErrorReporterScript = """
        (function () {
            function send(prefix, m) {
                try { if (window.chrome && window.chrome.webview)
                    window.chrome.webview.postMessage(prefix + String(m).slice(0, 300)); } catch (e) {}
            }
            function post(m) { send("GERGUR_ERR:", m); }
            window.addEventListener("error", function (e) {
                var el = e.target;
                // A failed subresource surfaces here with an empty message. Hand the
                // host the url instead: most of these are requests our own blocker
                // killed, and it is the only side that can tell.
                if (el && el !== window && (el.src || el.href)) {
                    send("GERGUR_RES:", (el.tagName || "resource").toLowerCase() + " " + (el.src || el.href));
                    return;
                }
                // A cross-origin script served without CORS headers is reported
                // opaquely by the browser: no message, no file, no line. Say that,
                // rather than the bare "Script error" that explains nothing.
                post(e.message
                    ? e.message + (e.filename ? " @ " + e.filename : "")
                    : "Cross-origin script error (the browser hides the details)"); }, true);
            window.addEventListener("unhandledrejection", function (e) {
                post("Unhandled promise rejection: " + ((e.reason && e.reason.message) || e.reason || "")); });
            var oe = console.error;
            console.error = function () {
                post(Array.prototype.slice.call(arguments).map(String).join(" "));
                return oe.apply(this, arguments);
            };
        })();
        """;

    /// <summary>Raised when title/favicon/url/state changed - the strip repaints off this.</summary>
    public event EventHandler? Updated;
    /// <summary>Raised on successful navigation; used for the history log.</summary>
    public event EventHandler? PageLoaded;
    /// <summary>Accelerator keys pressed while the page has focus, forwarded for the shortcut router.</summary>
    public event KeyEventHandler? WebViewKeyDown;

    internal Tab(TabManager owner, string profile = "")
    {
        _owner = owner;
        Profile = profile;
    }

    internal Tab(TabManager owner, TabSnapshot snapshot)
        : this(owner, snapshot.Profile)
    {
        Url = snapshot.Url;
        _committedSource = Url;   // the address without a Glitch Deals token, as Url holds it
        Title = snapshot.Title;
    }

    /// <summary>
    /// The engine behind the view. UI thread only: WebView2 throws when CoreWebView2 is
    /// read from anywhere else, and the agent API's endpoints run on request threads.
    /// Use <see cref="HasView"/> there.
    /// </summary>
    internal CoreWebView2? Core => _webView?.CoreWebView2;

    /// <summary>
    /// The browser profile this tab is in (<see cref="Data.ProfileStore"/>): its cookies,
    /// sign-ins and saved passwords are that profile's. The empty string is the default
    /// profile. Fixed for the tab's life: a view cannot change profile, so moving a page to
    /// another profile is a new tab there. Safe from any thread.
    /// </summary>
    public string Profile { get; }

    /// <summary>The engine's name for this tab's profile, read when its view was built. Null before that.</summary>
    private string? _engineProfileName;

    /// <summary>
    /// Whether this tab has a page view, answered without touching WebView2, so it is safe
    /// from any thread.
    ///
    /// Added after the endpoints that report "that tab's page could not start" asked
    /// <see cref="Core"/> instead. That throws off the UI thread, so /open, /window and
    /// /navigate all created their tab and then answered 500. No test could see it, because
    /// a tab in a test never has a view and so never reaches WebView2; the live run did.
    /// </summary>
    public bool HasView => _webView is not null;

    /// <summary>
    /// Gives the page the keyboard focus, as a click on it would. Only for
    /// <see cref="AccountPick"/>: the engine shows its saved-account list to a focused page
    /// alone. UI thread.
    /// </summary>
    internal void FocusView() => _webView?.Focus();

    public bool IsCurrent => _owner.ActiveTab == this;

    /// <summary>Taken off the tab strip by the person and still playing; see <see cref="TabManager.TuckAwayAsync"/>.</summary>
    internal bool TuckedAway { get; set; }

    public bool IsPlayingAudio
    {
        get
        {
            try { return Core?.IsDocumentPlayingAudio ?? false; }
            catch { return false; }
        }
    }

    /// <summary>When this tab last began making sound. For <see cref="NowPlaying"/>.</summary>
    internal DateTime? SoundStartedUtc { get; private set; }

    /// <summary>When this tab was last heard: the moment its sound began or stopped.</summary>
    internal DateTime? SoundLastHeardUtc { get; private set; }

    /// <summary>The site this tab was on when its sound last began.</summary>
    internal string? SoundHost { get; private set; }

    private void OnPlayingAudioChanged(object? sender, object e)
    {
        var now = DateTime.UtcNow;
        if (IsPlayingAudio)
        {
            SoundStartedUtc = now;
            SoundHost = NowPlaying.HostOf(CommittedUrl);
        }
        SoundLastHeardUtc = now;
        if (IsPlayingAudio)
            ConsiderPlayingBehind();
        else
            StayUpForAWhile();   // between two songs, or paused: the next one may start any moment
        RaiseUpdated();   // the strip's note
    }

    /// <summary>
    /// How long a tab not in front stays up after its sound stopped or one of its media buttons
    /// was pressed. Longer than the silence between two songs.
    /// </summary>
    internal static readonly TimeSpan PlayingBehindGrace = TimeSpan.FromSeconds(60);

    private bool _playsBehind;
    private DateTime _upUntilUtc;

    /// <summary>
    /// Whether a tab not in front keeps its page up, out of sight, instead of being hidden.
    /// A page told it is hidden does not get on with its music: YouTube's player then takes no
    /// new playlist from the page when a song changes, hides its Next button, drops its
    /// handlers, and when that song ends plays whatever it last suggested, off the list
    /// (measured signed out, the same five endings: in front 5 of 5 stayed on the queue, hidden
    /// it left the playlist at the second). So not hidden while it is heard, for
    /// <see cref="PlayingBehindGrace"/> after, and always when it was hidden from the strip on
    /// purpose, where its controls are all the person has.
    /// </summary>
    internal static bool StaysUpBehind(bool tuckedAway, bool playing, DateTime now, DateTime upUntil) =>
        tuckedAway || playing || now < upUntil;

    /// <summary>Puts this tab's view where <see cref="StaysUpBehind"/> says, if it is not in front. UI thread.</summary>
    private void ConsiderPlayingBehind()
    {
        if (_disposed || _webView is not { } view || State != TabState.Hidden)
            return;
        bool up = StaysUpBehind(TuckedAway, IsPlayingAudio, DateTime.UtcNow, _upUntilUtc);
        if (up == _playsBehind)
            return;
        _playsBehind = up;
        if (up)
        {
            PlaceBehind(view);
        }
        else
        {
            view.Visible = false;
            PlaceInPageArea(view);
        }
    }

    /// <summary>
    /// Up, and out of the way. Beside the window's page area, so nothing can show through when
    /// no page covers it: a child window outside its parent is clipped. At full size: the page
    /// lays itself out as it would in front. A docked view that was never shown has no size.
    /// Off the Tab key's round, which only passes over hidden controls by itself: the person's
    /// keys must not land in a page they cannot see.
    /// </summary>
    internal static void PlaceBehind(Control view)
    {
        var size = view.Parent is { ClientSize: { Width: > 0, Height: > 0 } area } ? area : view.Size;
        view.TabStop = false;
        view.Dock = DockStyle.None;
        view.Bounds = new Rectangle(-size.Width - 64, 0, size.Width, size.Height);
        view.Visible = true;
    }

    /// <summary>Back where a tab's view lives, whether or not it was behind.</summary>
    internal static void PlaceInPageArea(Control view)
    {
        view.Dock = DockStyle.Fill;
        view.TabStop = true;
    }

    /// <summary>Keeps this tab up for <see cref="PlayingBehindGrace"/> from now, then looks again. UI thread.</summary>
    private void StayUpForAWhile()
    {
        _upUntilUtc = DateTime.UtcNow + PlayingBehindGrace;
        ConsiderPlayingBehind();
        if (!_lookingAgain)
            _ = LookAgainAfterGraceAsync();
    }

    private bool _lookingAgain;

    /// <summary>One at a time, however often the sound comes and goes: it waits out the latest grace.</summary>
    private async Task LookAgainAfterGraceAsync()
    {
        _lookingAgain = true;
        try
        {
            for (var left = _upUntilUtc - DateTime.UtcNow; !_disposed && left > TimeSpan.Zero; left = _upUntilUtc - DateTime.UtcNow)
                await Task.Delay(left + TimeSpan.FromSeconds(1));
            ConsiderPlayingBehind();
        }
        catch (Exception ex)
        {
            DebugLog.Write($"a tab playing behind could not be looked at again: {ex.Message}");
        }
        finally
        {
            _lookingAgain = false;
        }
    }

    /// <summary>
    /// What this tab's music is doing, asked of the page and then of the frames it holds
    /// (a player embedded from another site), and the frame that answered, null for the page
    /// itself. Null when nothing in it has media, or the tab has no live page; never wakes a
    /// parked tab, and never asks one of the browser's own pages. UI thread.
    /// </summary>
    internal async Task<(MediaState State, CoreWebView2Frame? Frame)?> ReadMediaAsync(TimeSpan budget)
    {
        if (Core is not { } core || RefusalFor(Url, _navigationUnderWay?.Uri, CommittedUrl) is not null)
            return null;
        var (json, inTime) = await WithBudget(core.ExecuteScriptAsync(MediaControl.ReadScript), budget, "null");
        if (inTime && MediaControl.Parse(json) is { HasMedia: true } own)
            return (own, null);
        IReadOnlyList<(CoreWebView2Frame Frame, string Result)> frames;
        try
        {
            frames = await ReadFramesAsync(MediaControl.ReadScript, budget);
        }
        catch (InternalPages.OwnPageRefusedException)
        {
            return null;   // went to one of the browser's own pages meanwhile
        }
        foreach (var (frame, answer) in frames)
        {
            if (MediaControl.Parse(answer) is { HasMedia: true } framed)
                return (framed, frame);
        }
        return null;
    }

    /// <summary>
    /// Runs one of the song recognizer's scripts (<see cref="Music.SongPage"/>) in this tab's
    /// page and answers what it said, or null when it said nothing in time. The page itself
    /// only: a player in another site's frame is not listened to. Never wakes the tab, and
    /// never runs in one of the browser's own pages. UI thread.
    /// </summary>
    internal async Task<string?> HearAsync(string js, TimeSpan budget)
    {
        if (Core is not { } core || RefusalFor(Url, _navigationUnderWay?.Uri, CommittedUrl) is not null)
            return null;
        var (json, inTime) = await WithBudget(core.ExecuteScriptAsync(js), budget, "null");
        return inTime ? json : null;
    }

    string Music.IHearingTab.Url => Url;
    bool Music.IHearingTab.IsPlayingAudio => IsPlayingAudio;
    DateTime? Music.IHearingTab.SoundStartedUtc => SoundStartedUtc;
    Task<string?> Music.IHearingTab.HearAsync(string js, TimeSpan budget) => HearAsync(js, budget);

    /// <summary>
    /// Presses play, pause, next or previous for this tab's music, where
    /// <see cref="ReadMediaAsync"/> found it. Answers what was done, or "none". UI thread.
    /// </summary>
    internal async Task<string> RunMediaAsync(MediaAction action, TimeSpan budget)
    {
        if (await ReadMediaAsync(budget) is not { } found || Core is not { } core)
            return "none";
        StayUpForAWhile();   // a song loading in a hidden page is what goes wrong
        string js = MediaControl.CommandScript(action);
        if (found.Frame is { } frame)
            return MediaControl.Done((await ReadFrameScriptAsync(frame, js, budget)).Result);
        var (json, inTime) = await WithBudget(core.ExecuteScriptAsync(js), budget, "null");
        return inTime ? MediaControl.Done(json) : "none";
    }

    /// <summary>
    /// Sets how loud this tab's music plays, where <see cref="ReadMediaAsync"/> found it. Answers
    /// "volume", or "none" when there is nothing to set. UI thread.
    /// </summary>
    internal async Task<string> SetMediaVolumeAsync(double level, TimeSpan budget)
    {
        if (await ReadMediaAsync(budget) is not { } found || Core is not { } core)
            return "none";
        string js = MediaControl.VolumeScript(level);
        if (found.Frame is { } frame)
            return MediaControl.Done((await ReadFrameScriptAsync(frame, js, budget)).Result);
        var (json, inTime) = await WithBudget(core.ExecuteScriptAsync(js), budget, "null");
        return inTime ? MediaControl.Done(json) : "none";
    }

    public bool CanGoBack
    {
        get { try { return Core?.CanGoBack ?? false; } catch { return false; } }
    }

    public bool CanGoForward
    {
        get { try { return Core?.CanGoForward ?? false; } catch { return false; } }
    }

    /// <summary>
    /// Whether a cached build should be thrown away and tried again.
    ///
    /// Caching a faulted build poisons the tab: every later read rethrows the same failure
    /// for the life of the process. Retrying it without limit is worse, because each
    /// attempt costs another engine start, so a browser whose engine cannot start at all
    /// would spend the rest of the session starting it once per request.
    ///
    /// So: retry a fault, but not more than <see cref="FailedBuildsBeforeGivingUp"/> times
    /// in a row, and not more often than <see cref="BetweenFailedBuilds"/>.
    /// </summary>
    internal static bool ShouldRebuild(int consecutiveFailures, TimeSpan sinceLastFailure)
    {
        // Only asked once there is no view and no build already on its way; those two
        // are EnsureLiveAsync's to check, and they used to be parameters here that its
        // only caller passed as constants, so the tests for them tested nothing real.
        if (consecutiveFailures == 0)
            return true;            // never tried, or the last one worked and the view went

        // Backed off rather than stopped. A runtime update or a briefly locked user data
        // folder is transient and multi-minute, and a tab that gave up for good would stay
        // dead until the browser was restarted.
        var wait = consecutiveFailures >= FailedBuildsBeforeGivingUp
            ? AfterGivingUp
            : BetweenFailedBuilds;
        return sinceLastFailure >= wait;
    }

    /// <summary>How many failed view builds in a row before a tab stops trying.</summary>
    internal const int FailedBuildsBeforeGivingUp = 3;

    /// <summary>The least time between two attempts to build a view that keeps failing.</summary>
    internal static readonly TimeSpan BetweenFailedBuilds = TimeSpan.FromSeconds(5);

    /// <summary>And once it has failed that many times, how long before trying again.</summary>
    internal static readonly TimeSpan AfterGivingUp = TimeSpan.FromMinutes(5);

    private int _failedBuilds;
    private DateTime _lastFailedBuildUtc = DateTime.MinValue;

    /// <summary>Creates and wires the WebView2 if this tab is discarded. Idempotent.</summary>
    private Task EnsureLiveAsync(bool navigateToStoredUrl = true)
    {
        // A closed tab builds nothing. A request still holding a reference to one would
        // otherwise start a whole engine view on every read, only for it to be thrown away.
        if (_disposed)
            return Task.CompletedTask;

        if (_webView is not null)
            return _ensureLiveTask ?? Task.CompletedTask;

        // One already on its way is joined, never raced. Two builds at once each assign
        // the view, the second overwrites the first, and the first is left parented and
        // running with nothing able to reach it: the leak this whole path exists to stop.
        if (_ensureLiveTask is { IsCompleted: false })
            return _ensureLiveTask;

        if (!ShouldRebuild(_failedBuilds, DateTime.UtcNow - _lastFailedBuildUtc))
        {
            // Backing off after repeated failures. The caller finds Core null and reports
            // that, rather than being handed a failure to rethrow.
            return Task.CompletedTask;
        }

        _ensureLiveTask = BuildAndCountAsync(navigateToStoredUrl, ++_buildGeneration);
        return _ensureLiveTask;
    }

    /// <summary>
    /// Which build is current. A failed build clears up after itself, and without this it
    /// could clear up after a newer one instead: take away the view a later build had just
    /// assigned, or forget that build was in flight.
    /// </summary>
    private int _buildGeneration;

    /// <summary>
    /// Builds the view, counts a failure, and never rethrows.
    ///
    /// Never, on purpose. This is awaited from ActivateAsync, which is reached from a tab
    /// click, which is an async void handler with nothing above it to catch, in an app
    /// with no unhandled exception handler at all. A view build failing while somebody
    /// clicked that tab took the whole browser down, session and all. The failure lives in
    /// the log and in a null Core, which is what every caller already checks for.
    /// </summary>
    private async Task BuildAndCountAsync(bool navigateToStoredUrl, int generation)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Breadcrumbs.Note($"{Id} building its view");
        // A build that never finishes says nothing by itself, and the tab that waits on it
        // never wakes. Said at fifteen seconds, while it is still hanging.
        using var stillRunning = new CancellationTokenSource();
        _ = Task.Delay(SlowBuild, stillRunning.Token).ContinueWith(
            _ => DebugLog.WriteAlways($"a tab's view ({Id}) is still being built after {SlowBuild.TotalSeconds:0}s"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        try
        {
            await CreateWebViewAsync(navigateToStoredUrl);
            _failedBuilds = 0;
            LastBuildFailure = null;
            Breadcrumbs.Note($"{Id} view built in {watch.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            // Always written, since this is the only place the cause lands: the message the
            // person sees says the page could not start, not why. Without the url, which is
            // their browsing and only belongs in the log when they turned tracing on. The
            // back-off bounds how often this can run.
            DebugLog.WriteAlways($"view build failed: {ex.Message}");
            DebugLog.Write($"view build failed url={Url}");

            // Closed while it was building: nobody to tell, and "could not start" about a
            // tab the person has just closed would be nonsense.
            if (_disposed)
                return;

            // Only this build's mess. If a newer one has started since, the view and the
            // in-flight task belong to it.
            if (generation != _buildGeneration)
                return;

            // Whatever the failed build left goes now, not on the next attempt. A view
            // assigned before the fault is live, parented and backed by a renderer while
            // the tab still calls itself Discarded, so nothing else can ever
            // reclaim it, and for a background tab nobody reads again there is no next
            // attempt to clear it up.
            DropView();
            _failedBuilds++;
            _lastFailedBuildUtc = DateTime.UtcNow;
            LastBuildFailure = ex.Message;
            Breadcrumbs.Note($"{Id} view failed to build after {watch.ElapsedMilliseconds}ms");
            RaiseBuildFailed();
        }
        finally
        {
            stillRunning.Cancel();
        }
    }

    /// <summary>How long a view may take to build before the log says it is still going.</summary>
    internal static readonly TimeSpan SlowBuild = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether a failure to start is told to the person, through the window's status bar.
    /// Off while an agent's tab is on trial: if its page cannot start it is taken away
    /// again (<see cref="TabManager.OpenOrDiscardAsync"/>), and "could not start, click it
    /// to try again" about a tab that is no longer there sent the person looking for it.
    /// </summary>
    internal bool ReportsBuildFailure { get; set; } = true;

    private void RaiseBuildFailed()
    {
        if (ReportsBuildFailure)
            ViewBuildFailed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The engine failed to build this tab's view and nothing is building one now. Not the
    /// same as having no view: a retry after an earlier failure that is still under way has
    /// no view and a failure on record, and reporting that as "could not start" had the
    /// caller start another build while this one was about to land.
    ///
    /// Plain field reads, so the agent server can ask from its own threads.
    /// </summary>
    internal bool CouldNotStart
        => _webView is null && LastBuildFailure is not null && _ensureLiveTask is not { IsCompleted: false };

    private async Task CreateWebViewAsync(bool navigateToStoredUrl)
    {
        DebugLog.Write($"CreateWebView url={Url} navigate={navigateToStoredUrl}");
        var webView = await _owner.Env.CreateWebViewAsync(_owner.Host, visible: false, agentWindow: _owner.IsAgentWindow(), profile: Profile);

        // Closed while the engine was starting, which on a cold start is seconds. Without
        // this the view arrives after nobody is left to own it and stays parented and
        // running for the life of the app.
        if (_disposed)
        {
            try { webView.Parent?.Controls.Remove(webView); } catch { }
            webView.Dispose();
            return;
        }

        // Torn off into another window while the engine was starting. The view was
        // parented into the window this tab belonged to when the build began, and the
        // move could not take it along because it did not exist yet, so the page would
        // have been drawn in the window the tab had just left. Sideways dragging makes
        // tearing a tab off quick enough to hit this.
        if (webView.Parent != _owner.Host)
            _owner.Host.Controls.Add(webView);

        _webView = webView;
        var core = webView.CoreWebView2;
        // Before anything is navigated, so a muted tab, or one in a hidden agent window, never
        // makes a sound.
        _silencedByWindow = _owner.IsHiddenWindow();
        if (EngineIsToldMuted)
            core.IsMuted = true;

        core.DocumentTitleChanged += OnDocumentTitleChanged;
        core.SourceChanged += OnSourceChanged;
        core.ContentLoading += OnContentLoading;
        core.HistoryChanged += OnHistoryChanged;
        core.FaviconChanged += OnFaviconChanged;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.ProcessFailed += OnProcessFailed;
        core.FrameCreated += OnFrameCreated;
        core.WebMessageReceived += OnWebMessageReceived;
        core.WindowCloseRequested += OnWindowCloseRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.IsDefaultDownloadDialogOpenChanged += OnDefaultDownloadDialogOpenChanged;
        core.ContainsFullScreenElementChanged += OnContainsFullScreenElementChanged;
        core.IsDocumentPlayingAudioChanged += OnPlayingAudioChanged;
        core.ScriptDialogOpening += OnScriptDialogOpening;
        // An agent's window answers alert, confirm, prompt and "leave this page?" itself:
        // shown, they would be modal boxes from a window the person cannot see, and the
        // agent's next call into the page would wait on them for good. Off before the first
        // navigation, which is when the engine reads it.
        if (_owner.IsAgentWindow())
            core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Find.MatchCountChanged += OnFindStatusChanged;
        core.Find.ActiveMatchIndexChanged += OnFindStatusChanged;
        webView.KeyDown += OnWebViewKeyDown;

        _owner.Blocker.Attach(core);
        _engineProfileName = core.Profile.ProfileName;
        if (CleanupScriptFor(_owner.Env.Settings, _engineProfileName) is { } script)
        {
            // Recorded before the await, so a settings change arriving during it sees this
            // registration and can take it away again.
            var adding = core.AddScriptToExecuteOnDocumentCreatedAsync(script);
            _pageCleanupScript = (core, adding, script);
            await adding;
        }
        await core.AddScriptToExecuteOnDocumentCreatedAsync(ErrorReporterScript);
        // Gmail's service worker wedges every page it controls here; see SiteWorkarounds.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(SiteWorkarounds.GmailNoServiceWorkerScript);
        // The site's own play, pause and next, for the toolbar's now-playing control.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaControl.HookScript);
        // A playlist song YouTube would start at its very end, which skips it.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaControl.SongStartScript);
        // A code the person applies at a checkout, for the price check's list of their codes.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Shopping.Checkout.WatchScript);
        // Which Google account the person picks on a sign-in; see GoogleSignIn.
        await core.AddScriptToExecuteOnDocumentCreatedAsync(GoogleSignIn.ChoiceScript);
        // Google's own sign-in chooser, the one the browser draws, watched in an agent's window
        // only; before the first navigation so a page that asks at once is seen.
        await RefreshFedCmAsync();

        State = TabState.Hidden;
        ConsiderPlayingBehind();   // a hidden tab rebuilt out of sight stays up like before
        if (navigateToStoredUrl && Url is not ("" or "about:blank"))
            TryNavigateCore(Url);
        RaiseUpdated();
    }

    /// <summary>
    /// Sends the tab to <paramref name="url"/> once a build that is still running finishes,
    /// on the thread that asked. Nothing happens if the build fails, the tab closes, or the
    /// tab has been pointed somewhere else by then.
    /// </summary>
    private void NavigateWhenBuilt(Task building, string url)
    {
        if (building.IsCompleted)
            return;

        // One slot, and the latest ask takes it. Each ask used to keep a continuation of its
        // own that checked the url had not moved since it was made, so the first to run
        // navigated and moved it, and every later ask then stood down: two navigations
        // during one slow build ended on the first, and the caller who asked last and was
        // told "not loaded yet" never got their page.
        bool alreadyWaiting = DeferredNavigation is not null;
        DeferredNavigation = url;
        _deferredFromUrl = Url;
        if (alreadyWaiting)
            return;

        var here = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();
        _ = building.ContinueWith(
            _ =>
            {
                string? wanted = DeferredNavigation;
                DeferredNavigation = null;
                if (wanted is null || !ShouldNavigateWhenBuilt(_disposed, _webView is not null, Url, _deferredFromUrl))
                    return;
                if (TryNavigateCore(wanted))
                {
                    Url = wanted;
                    RaiseUpdated();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            here);
    }

    /// <summary>
    /// A navigation asked for while the view was still being built, which happens when the
    /// view arrives, or null when there is none waiting.
    /// </summary>
    internal string? DeferredNavigation { get; private set; }

    // What the tab's url was when that navigation was asked for. If it has moved since,
    // somebody navigated the tab themselves in the meantime, and theirs stands.
    private string _deferredFromUrl = "";

    // The page cleanup script and the engine it was registered with, so turning the
    // setting off can take it away again. Keyed by engine because a rebuilt view starts
    // with nothing registered, whatever an old one had. The id is held as the task that
    // produces it and recorded before that task is awaited: recorded after, two changes
    // inside one round trip both saw nothing registered, the script went in twice and ran
    // twice on every page, and turning it off later took away only one of the two.
    //
    // The text is kept as well, because it carries the relaxed sites: a change to that list
    // swaps the registered script for one with the new list in it.
    private (CoreWebView2 Core, Task<string> Id, string Text)? _pageCleanupScript;

    /// <summary>
    /// The frames the page's own document holds (not frames inside those), for signing in to a
    /// form inside one (/login). UI thread only.
    /// </summary>
    private readonly List<CoreWebView2Frame> _frames = [];

    private void OnFrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e)
    {
        var frame = e.Frame;
        _frames.Add(frame);
        frame.Destroyed += (_, _) => _frames.Remove(frame);
    }

    /// <summary>
    /// Runs script in each frame the page's own document holds, at most twenty, and gives back
    /// what each answered in time. UI thread. Nothing when the tab has no live page.
    /// </summary>
    internal async Task<IReadOnlyList<(CoreWebView2Frame Frame, string Result)>> ReadFramesAsync(string js, TimeSpan budget)
    {
        if (Core is null)
            return [];
        RefuseOwnPage();
        var asked = _frames.Where(f => !FrameGone(f)).Take(20).ToList();
        var answers = await Task.WhenAll(asked.Select(f => ReadFrameScriptAsync(f, js, budget)));
        return asked.Zip(answers).Where(x => x.Second.InTime).Select(x => (x.First, x.Second.Result)).ToList();
    }

    /// <summary>Runs script in one of this page's frames. UI thread. Not in time when the frame is gone.</summary>
    internal async Task<(string Result, bool InTime)> ReadFrameScriptAsync(CoreWebView2Frame frame, string js, TimeSpan budget)
    {
        if (Core is null || FrameGone(frame) || !_frames.Contains(frame))
            return ("null", false);
        try
        {
            var (result, inTime) = await WithBudget(frame.ExecuteScriptAsync(js), budget, "null");
            return (result ?? "null", inTime);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            DebugLog.Write($"a frame's script failed: {ex.Message}");
            return ("null", false);
        }
    }

    /// <summary>Whether the frame is gone (its page navigated away, or the frame was removed). UI thread.</summary>
    internal static bool FrameGone(CoreWebView2Frame frame)
    {
        try
        {
            return frame.IsDestroyed() != 0;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>The FedCM chooser watch, in an agent's window only; see <see cref="FedCmWatch"/>.</summary>
    private FedCmWatch? _fedCm;
    private bool _fedCmStarting;   // UI thread only

    /// <summary>The FedCM watch, for any thread; null outside an agent's window.</summary>
    internal FedCmWatch? FedCm => Volatile.Read(ref _fedCm);

    /// <summary>
    /// Watches FedCM in an agent's window and stops in the person's. UI thread. A start still
    /// under way when the tab moves is settled when it lands, by where the tab is then (no
    /// await between that look and keeping or stopping it). A start the engine refuses is
    /// written down and not tried again until the next view or move.
    /// </summary>
    private async Task RefreshFedCmAsync()
    {
        if (Core is not { } core)
            return;
        bool agentWindow = _owner.IsAgentWindow();
        if (!agentWindow)
        {
            if (Interlocked.Exchange(ref _fedCm, null) is { } old)
                old.Stop();
            return;
        }
        if (_fedCm is not null || _fedCmStarting)
            return;
        _fedCmStarting = true;
        try
        {
            var watch = await FedCmWatch.StartAsync(core);
            if (watch is null)
                return;
            if (Core != core || !_owner.IsAgentWindow())
                watch.Stop();
            else
                Volatile.Write(ref _fedCm, watch);
        }
        finally
        {
            _fedCmStarting = false;
        }
    }

    /// <summary>The cleanup script these settings want registered in a view of this profile, or none. Whether uBO Lite runs is per profile.</summary>
    private static string? CleanupScriptFor(Settings settings, string engineProfileName)
        => settings.PageAdCleanup
            ? Blocking.PageCleanup.ScriptFor(Blocking.RelaxedSites.Parse(settings.RelaxedSites), Blocking.UBlockLite.IsLoadedIn(engineProfileName))
            : null;

    // Settings that changed while this tab was suspended, applied when it wakes. Nothing is
    // pushed into a suspended view, because calls into one can wake it, and a tab woken
    // for a settings change it cannot show is memory the sleep timer already won back.
    private Settings? _settingsWhileAsleep;

    /// <summary>
    /// Brings this tab's page settings in line with <paramref name="settings"/> without a
    /// rebuild. The colour scheme, tracking prevention and the autofill switches take
    /// effect at once; the page cleanup script from the next page this tab loads, since it
    /// runs as a document is created. A suspended tab takes them when it wakes.
    /// </summary>
    internal async Task ApplySettingsLiveAsync(Settings settings)
    {
        if (State == TabState.Suspended)
        {
            _settingsWhileAsleep = settings;
            return;
        }
        // One at a time: the swap below awaits between taking the old script out and putting
        // the new one in, and two changes inside that moment registered the script twice.
        await _settingsGate.WaitAsync();
        try
        {
            // Inside the try: the getter itself throws once the browser process is gone,
            // and this task is discarded by its caller, so nothing else would see it.
            if (Core is not { } core)
                return;
            BrowserEnvironment.ApplyViewSettings(core, settings, _owner.IsAgentWindow());
            bool registered = _pageCleanupScript is { } current && current.Core == core;
            string? wanted = CleanupScriptFor(settings, _engineProfileName ?? core.Profile.ProfileName);
            // Turned off, or a different script wanted (the relaxed sites changed, or the
            // file did): the one there goes first, so a page never runs two.
            if (registered && wanted != _pageCleanupScript!.Value.Text)
            {
                var added = _pageCleanupScript.Value.Id;
                _pageCleanupScript = null;
                registered = false;
                core.RemoveScriptToExecuteOnDocumentCreated(await added);
            }
            if (wanted is not null && !registered)
            {
                var adding = core.AddScriptToExecuteOnDocumentCreatedAsync(wanted);
                _pageCleanupScript = (core, adding, wanted);
                await adding;
            }
        }
        catch (Exception ex)
        {
            // A renderer that died a moment ago. The next build takes the settings anyway.
            DebugLog.Write($"live settings not applied url={Url}: {ex.Message}");
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private readonly SemaphoreSlim _settingsGate = new(1, 1);

    /// <summary>
    /// Whether a navigation held for a slow build should go ahead now it has finished: only
    /// into a view that exists, for a tab that is still open, that nobody has since sent
    /// somewhere else.
    /// </summary>
    internal static bool ShouldNavigateWhenBuilt(bool disposed, bool hasView, string urlNow, string urlWhenAsked)
        => !disposed && hasView && urlNow == urlWhenAsked;

    /// <summary>
    /// What to tell a person whose tab's page could not start, worded from how long they
    /// actually have to wait. It said "in a few seconds" whatever the back-off was, which
    /// after three failures in a row is five minutes.
    /// </summary>
    internal static string CouldNotStartMessage(DateTime? nextAttemptUtc, DateTime nowUtc)
    {
        // Nothing retries on a timer. A retry happens when the tab is clicked, read, or its
        // window comes back, so "it will try again in" had the person waiting for
        // something that was never going to happen by itself.
        const string lead = "That tab's page could not start.";
        int seconds = SecondsUntil(nextAttemptUtc, nowUtc);
        if (seconds == 0)
            return lead + " Click it to try again.";
        if (seconds < 60)
            return $"{lead} Click it to try again after {DescribeWait(seconds)}.";
        return $"{lead} Click it to try again after {DescribeWait(seconds)}, or restart Gergur.";
    }

    /// <summary>Whole seconds until <paramref name="nextAttemptUtc"/>, and 0 when that is now or past.</summary>
    internal static int SecondsUntil(DateTime? nextAttemptUtc, DateTime nowUtc)
        => nextAttemptUtc is { } next && next > nowUtc ? (int)Math.Ceiling((next - nowUtc).TotalSeconds) : 0;

    /// <summary>
    /// "4 seconds", "1 second", "5 minutes". One wording for the status bar and the agent
    /// API alike; they were two copies and only one of them was tested.
    /// </summary>
    internal static string DescribeWait(int seconds)
    {
        if (seconds < 60)
            return seconds == 1 ? "1 second" : $"{seconds} seconds";
        int minutes = (seconds + 59) / 60;
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }

    /// <summary>
    /// When the next attempt to start this tab's page will be allowed, or null when one
    /// can be made now. For telling a person how long to wait, which used to say "a few
    /// seconds" even during the five minute back-off.
    /// </summary>
    public DateTime? NextBuildAttemptUtc
    {
        get
        {
            if (_failedBuilds == 0)
                return null;
            var wait = _failedBuilds >= FailedBuildsBeforeGivingUp ? AfterGivingUp : BetweenFailedBuilds;
            var next = _lastFailedBuildUtc + wait;
            return next > DateTime.UtcNow ? next : null;
        }
    }

    public async Task ActivateAsync()
    {
        if (_disposed)
            return;
        int failedBefore = _failedBuilds;
        Breadcrumbs.Note($"{Id} show ({State})");
        await EnsureLiveAsync();
        if (_disposed)
            return;
        // The person went to another tab while this one was waking, which for a discarded
        // tab is seconds of building a view. Showing it now would put its page over the tab
        // the strip says is selected, and every tab clicked after it would be fighting it.
        // Built and left hidden is what a background tab looks like.
        if (_webView is not null && _owner is { } manager && manager.ActiveTab != this)
        {
            Breadcrumbs.Note($"{Id} woke after the person moved on, left hidden");
            LastActiveUtc = DateTime.UtcNow;   // built just now
            return;
        }
        if (_webView is null)
        {
            // Clicked during the back-off after a failed build: nothing was attempted, so
            // nothing would have been said, and the blank area went unexplained. That is
            // the silent state this event was added to end, reached on the second click.
            // Only then, though: a build that failed just now, this one or one it joined,
            // has already said so, and saying it twice is noise.
            if (LastBuildFailure is not null && _failedBuilds == failedBefore)
                RaiseBuildFailed();
            return;
        }
        _playsBehind = false;
        PlaceInPageArea(_webView);   // it may have been playing behind, out of the page area
        _webView.Visible = true; // auto-resumes a suspended page
        _webView.BringToFront();
        HasRendered = true;
        if (_lowMemoryApplied)
            SetLowMemoryTarget(false);
        State = TabState.Active;
        LastActiveUtc = DateTime.UtcNow;
        RaiseUpdated();
    }

    public void Deactivate()
    {
        if (State is TabState.Discarded)
            return;
        if (_webView is not null)
            _webView.Visible = false;
        // Hiding a suspended view does not resume it, so it stays Suspended. Calling it
        // Hidden lied about a frozen page, and now also let settings held for it while it
        // slept be pushed into the suspended engine, which can wake it for nothing: the
        // active tab of a minimised window, switched away from by an agent.
        if (State != TabState.Suspended)
            State = TabState.Hidden;
        LastActiveUtc = DateTime.UtcNow;
        // Hidden first and then put up again rather than never hidden: hiding is what takes the
        // keyboard away from a page, and the person's keys must not go on to a tab out of sight.
        _playsBehind = false;
        ConsiderPlayingBehind();
        RaiseUpdated();
    }

    public void FocusPage() => _webView?.Focus();

    // ------------------------------------------------------------------ zoom, audio, find

    /// <summary>Page zoom for this tab, 25% to 500%. Per tab, as in every real browser.</summary>
    public double ZoomFactor
    {
        get => _webView?.ZoomFactor ?? 1.0;
        set
        {
            if (_webView is not null)
                _webView.ZoomFactor = Math.Clamp(value, 0.25, 5.0);
        }
    }

    /// <summary>Silences a tab without pausing it. Note an audible tab is exempt from
    /// suspension whether or not it is muted: it is still doing work.
    ///
    /// Remembered on the tab as well as set on the engine, and given to every view the tab
    /// builds. A mute used to live only in the engine, so a tab with no view yet could not
    /// be muted at all, and a rebuilt view came back audible. That first case is the one an
    /// agent needs: a tab it opens muted has to be silent from its first frame, not from
    /// the moment after the page has already started playing.
    ///
    /// This is the choice (the person's Ctrl+M, an agent's muted tab). The engine is also
    /// told to be silent while the tab is in a hidden agent window (<see cref="SilencedByWindow"/>),
    /// which is not a choice and is not reported here: shown again, the tab plays as chosen.</summary>
    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyMute();
            RaiseUpdated(); // the strip marks muted tabs
        }
    }

    private bool _muted;

    // Read from the window on the UI thread; a plain field so other threads can report it.
    private volatile bool _silencedByWindow;

    /// <summary>
    /// Whether the window this tab is in keeps it silent: an agent's window the person cannot
    /// see. The person asked never to hear an agent's hidden work, a video it plays to check
    /// something included; its page still plays, only the sound is off. Showing the window
    /// gives the sound back, hiding it takes it away (<see cref="RefreshSound"/>).
    /// </summary>
    internal bool SilencedByWindow => _silencedByWindow;

    /// <summary>What the engine is told: silent when muted by choice, or by a hidden window.</summary>
    internal static bool EngineMuted(bool muted, bool silencedByWindow) => muted || silencedByWindow;

    /// <summary>What this tab tells the engine, every time it tells it anything about sound.</summary>
    internal bool EngineIsToldMuted => EngineMuted(_muted, _silencedByWindow);

    /// <summary>
    /// Asks the window again whether it is a hidden agent window and sets the sound to match.
    /// Called when a view is built, when the tab moves to another window, and by the window
    /// when it is hidden or shown. It does not raise Updated: the tab's own choice, which is
    /// what the strip shows, has not changed.
    /// </summary>
    internal void RefreshSound()
    {
        _silencedByWindow = _owner.IsHiddenWindow();
        ApplyMute();
    }

    private void ApplyMute()
    {
        try
        {
            if (Core is { } core)
                core.IsMuted = EngineIsToldMuted;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            DebugLog.Write($"the sound setting could not be changed: {ex.Message}");
        }
    }

    /// <summary>
    /// The page called window.close(). Chromium only honours that for windows opened by
    /// script, which is exactly what an OAuth sign-in popup is: the provider closes it
    /// once the handshake lands, and the tab should go with it.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>A download started on this tab; the window hands it to the shared list.</summary>
    public event DownloadListener? DownloadStarted;

    /// <summary>
    /// A window taking a download of this tab's: true once it lists it, false when it cannot
    /// (a window still starting), which leaves the download to the engine's own flyout rather
    /// than downloading with nothing saying so.
    /// </summary>
    public delegate bool DownloadListener(Tab tab, CoreWebView2DownloadOperation operation);

    /// <summary>Raised when a find pass reports new counts, so the find bar can redraw.</summary>
    public event EventHandler? FindStatusChanged;
    /// <summary>Raised when the page enters or leaves its own fullscreen, which for a
    /// video means the chrome has to get out of the way.</summary>
    public event EventHandler<bool>? FullScreenChanged;

    /// <summary>Whether the page is in its own fullscreen right now. False with no view to ask.</summary>
    public bool IsFullScreen
    {
        get
        {
            try
            {
                return Core?.ContainsFullScreenElement ?? false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
                or System.Runtime.InteropServices.COMException)
            {
                // A view being taken down answers by throwing, and the answer then is "no".
                return false;
            }
        }
    }

    /// <summary>
    /// Asks the page to leave its fullscreen. Fire and forget: the window does not wait on the
    /// answer, because a page that ignores the request is the case this is for.
    /// </summary>
    public void ExitFullScreen()
    {
        try
        {
            _ = Core?.ExecuteScriptAsync("document.fullscreenElement && document.exitFullscreen()");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException
            or System.Runtime.InteropServices.COMException)
        {
            // Nothing to ask, so nothing to leave.
        }
    }

    /// <summary>
    /// What the window in front of this tab decided when the page last asked for the whole
    /// screen: see <see cref="FullScreenPolicy"/>. Kept here and not in the window, so it goes
    /// with the tab when it is moved to another window and is gone when the tab is.
    /// </summary>
    internal FullScreenVerdict FullScreenVerdict { get; set; }

    private long _agentActedTicks;

    /// <summary>
    /// Records that an agent has just run something in this page. Script run through the engine
    /// counts as a click by the person for the purposes of a fullscreen request, so the window
    /// uses this to tell a video the person sent fullscreen from one an agent's click did.
    /// </summary>
    internal void NoteAgentAction() => Interlocked.Exchange(ref _agentActedTicks, DateTime.UtcNow.Ticks);

    // Marks taken from one counter shared by every tab, so their order is the order things
    // happened in: a clock can step back, and two readings inside its resolution tie.
    private static long s_marks;
    private long _documentStarted;     // when the document on screen began (ContentLoading)
    private long _agentScript;         // when an agent's script last started or ended here
    private int _agentScriptsRunning;
    // 1 after a Back or Forward in a tab an agent has scripted, until a page loads afresh: a
    // page restored from the back-forward cache is the old document, script and all, and
    // whether the engine says it began again was not established.
    private int _historyAfterScript;
    // The last main-frame navigation started, and whether it was Back or Forward. UI thread only.
    private (ulong Id, bool History)? _lastNavigationStarted;

    /// <summary>An agent's script (/eval) is about to run in this tab. Pair with <see cref="AgentScriptOver"/>.</summary>
    internal void AgentScriptStarting()
    {
        Interlocked.Increment(ref _agentScriptsRunning);
        Interlocked.Exchange(ref _agentScript, Interlocked.Increment(ref s_marks));
    }

    /// <summary>
    /// The script is over, however it ended. Marked again: one asked for on one page runs on
    /// the next if the tab moves on in between, and this mark is later than that page's start.
    /// </summary>
    internal void AgentScriptOver()
    {
        Interlocked.Exchange(ref _agentScript, Interlocked.Increment(ref s_marks));
        Interlocked.Decrement(ref _agentScriptsRunning);
    }

    /// <summary>
    /// Whether an agent's script may have run, or be running, in the document now on screen.
    /// A saved password is not sent from such a page (/login): the script could have pointed
    /// the form somewhere else, or be waiting to read what is typed.
    /// </summary>
    internal bool AgentScriptedThisDocument => ScriptedThisDocument(
        Volatile.Read(ref _agentScriptsRunning), Interlocked.Read(ref _agentScript),
        Interlocked.Read(ref _documentStarted), Volatile.Read(ref _historyAfterScript) != 0);

    /// <summary>
    /// A script running now, one marked at or after the document began, or a Back or Forward
    /// since a script all count; a tab never scripted does not.
    /// </summary>
    internal static bool ScriptedThisDocument(int running, long scriptMark, long documentMark, bool historyAfterScript)
        => running > 0 || historyAfterScript || (scriptMark != 0 && scriptMark >= documentMark);

    private readonly object _driverGate = new();
    private string? _driverKey;
    private DateTime _drivenUtc;

    /// <summary>
    /// Records which agent is acting in this tab, as each of its requests starts, so a
    /// download the tab starts can be put down to that agent and listed to it alone.
    /// </summary>
    internal void NoteDrivenBy(string agentKey)
    {
        lock (_driverGate)
        {
            _driverKey = agentKey;
            _drivenUtc = DateTime.UtcNow;
        }
    }

    /// <summary>The agent that acted in this tab within <paramref name="span"/> of <paramref name="nowUtc"/>, or null.</summary>
    internal string? DrivenWithin(TimeSpan span, DateTime nowUtc)
    {
        lock (_driverGate)
            return _driverKey is not null && nowUtc - _drivenUtc < span ? _driverKey : null;
    }

    /// <summary>A page dialog this tab answered by itself, for the agent to read back.</summary>
    /// <param name="Kind">alert, confirm, prompt or beforeunload.</param>
    /// <param name="Answer">What a prompt was answered with, or null.</param>
    internal sealed record DialogSeen(DateTime AtUtc, string Kind, string Message, bool Accepted, string? Answer);

    internal const int MaxDialogs = 10;

    /// <summary>
    /// A page dialog in the person's window while the engine still has its own turned off:
    /// asked of them in a plain box, after the engine's event has returned, which is when a
    /// modal window may come up without the engine throwing on the re-entry.
    /// </summary>
    private void AskPersonInstead(CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        CoreWebView2Deferral deferral;
        try
        {
            deferral = e.GetDeferral();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            DebugLog.Write($"a page dialog could not be deferred: {ex.Message}");
            return;
        }
        var host = _owner.Host;
        void Answer()
        {
            try
            {
                var window = host.FindForm();
                string site = Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "This page";
                string title = $"{site} says";
                switch (e.Kind)
                {
                    case CoreWebView2ScriptDialogKind.Alert:
                        MessageBox.Show(window, e.Message, title, MessageBoxButtons.OK);
                        e.Accept();
                        break;
                    case CoreWebView2ScriptDialogKind.Confirm:
                        if (MessageBox.Show(window, e.Message, title, MessageBoxButtons.OKCancel) == DialogResult.OK)
                            e.Accept();
                        break;
                    case CoreWebView2ScriptDialogKind.Prompt:
                        if (PromptBox.Ask(window, title, e.Message, e.DefaultText) is { } answer)
                        {
                            e.ResultText = answer;
                            e.Accept();
                        }
                        break;
                    default:
                        if (MessageBox.Show(window, "Leave this page? Changes you made may not be saved.", title, MessageBoxButtons.OKCancel) == DialogResult.OK)
                            e.Accept();
                        break;
                }
            }
            catch (Exception ex)
            {
                // Run from BeginInvoke, where anything escaping would reach the thread
                // exception handler the app does not have. The page gets Cancel.
                DebugLog.WriteAlways($"a page dialog could not be shown: {ex}");
            }
            finally
            {
                try { deferral.Complete(); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            }
        }
        try
        {
            host.BeginInvoke(Answer);
        }
        catch (InvalidOperationException)
        {
            // The window is gone; so is the page that asked.
            try { deferral.Complete(); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        }
    }
    private readonly object _dialogGate = new();
    private readonly List<DialogSeen> _dialogs = new();
    private int _dialogCount;
    private bool _acceptDialogs = true;
    private string? _promptAnswer;

    /// <summary>The last few dialogs this tab answered, the newest last. Any thread.</summary>
    internal IReadOnlyList<DialogSeen> RecentDialogs
    {
        get { lock (_dialogGate) return _dialogs.ToArray(); }
    }

    /// <summary>How many dialogs this tab has answered, ever: a mark to tell which came after a click.</summary>
    internal int DialogCount
    {
        get { lock (_dialogGate) return _dialogCount; }
    }

    /// <summary>The dialogs answered after <paramref name="mark"/>, a <see cref="DialogCount"/> taken earlier.</summary>
    internal IReadOnlyList<DialogSeen> DialogsSince(int mark)
    {
        lock (_dialogGate)
        {
            int newer = Math.Min(_dialogCount - mark, _dialogs.Count);
            return newer <= 0 ? [] : _dialogs.Skip(_dialogs.Count - newer).ToArray();
        }
    }

    /// <summary>
    /// How the next dialogs are answered: confirm and prompt accepted (OK) or dismissed
    /// (Cancel), and the text a prompt gets (null: its default). Alerts are always OK, and
    /// "leave this page?" always leaves, since an agent navigating meant to. Any thread.
    /// </summary>
    internal (bool Accept, string? PromptAnswer) DialogPolicy
    {
        get { lock (_dialogGate) return (_acceptDialogs, _promptAnswer); }
        set { lock (_dialogGate) { _acceptDialogs = value.Accept; _promptAnswer = value.PromptAnswer; } }
    }

    /// <summary>Whether a dialog is accepted and what a prompt says, by its kind and the policy. Apart from the engine, for tests.</summary>
    internal static (bool Accept, string? Text) AnswerFor(string kind, string defaultText, bool acceptPolicy, string? promptAnswer)
        => kind switch
        {
            "alert" or "beforeunload" => (true, null),
            "prompt" => acceptPolicy ? (true, promptAnswer ?? defaultText) : (false, null),
            _ => (acceptPolicy, null),
        };

    /// <summary>Keeps a dialog this tab answered, the last <see cref="MaxDialogs"/> of them, each message cut to 500 characters.</summary>
    internal void RecordDialog(string kind, string message, bool accepted, string? answer)
    {
        lock (_dialogGate)
        {
            _dialogs.Add(new DialogSeen(DateTime.UtcNow, kind, message.Length > 500 ? message[..500] : message, accepted, answer));
            if (_dialogs.Count > MaxDialogs)
                _dialogs.RemoveAt(0);
            _dialogCount++;
        }
    }

    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        // Only raised with the engine's own dialogs off, which is an agent's window, or one
        // that has just become the person's and not navigated since.
        if (!_owner.IsAgentWindow())
        {
            AskPersonInstead(e);
            return;
        }
        try
        {
            string kind = e.Kind switch
            {
                CoreWebView2ScriptDialogKind.Alert => "alert",
                CoreWebView2ScriptDialogKind.Confirm => "confirm",
                CoreWebView2ScriptDialogKind.Prompt => "prompt",
                _ => "beforeunload",
            };
            var (accept, prompt) = DialogPolicy;
            var (yes, text) = AnswerFor(kind, e.DefaultText ?? "", accept, prompt);
            if (text is not null)
                e.ResultText = text;
            if (yes)
                e.Accept();
            RecordDialog(kind, e.Message ?? "", yes, text);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            DebugLog.Write($"a page dialog could not be answered: {ex.Message}");
        }
    }

    /// <summary>Whether <see cref="NoteAgentAction"/> was called within the last <paramref name="span"/>.</summary>
    internal bool AgentActedWithin(TimeSpan span)
    {
        long ticks = Interlocked.Read(ref _agentActedTicks);
        return ticks != 0 && DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < span;
    }

    public int FindMatchCount { get; private set; }
    public int FindActiveMatch { get; private set; }

    /// <summary>Starts or updates a find. An empty term clears the highlights.</summary>
    public async Task FindAsync(string term, bool caseSensitive = false)
    {
        if (Core?.Find is not { } find)
            return;
        try
        {
            if (string.IsNullOrEmpty(term))
            {
                find.Stop();
                FindMatchCount = FindActiveMatch = 0;
                FindStatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
            var options = _owner.Env.Core.CreateFindOptions();
            options.FindTerm = term;
            options.IsCaseSensitive = caseSensitive;
            options.ShouldHighlightAllMatches = true;
            options.SuppressDefaultFindDialog = true; // our own bar draws the counts
            await find.StartAsync(options);
        }
        catch
        {
            // Find is a convenience; a page that refuses it must not break the tab.
        }
    }

    public void FindNext() { try { Core?.Find?.FindNext(); } catch { } }

    public void FindPrevious() { try { Core?.Find?.FindPrevious(); } catch { } }

    public void StopFind()
    {
        try { Core?.Find?.Stop(); } catch { }
        FindMatchCount = FindActiveMatch = 0;
    }

    /// <summary>Opens the engine's print dialog for this page.</summary>
    public void ShowPrintUi()
    {
        try { Core?.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); } catch { }
    }

    /// <summary>Renders the page straight to a PDF file. True when it was written.</summary>
    public async Task<bool> PrintToPdfAsync(string path)
    {
        try { return Core is { } core && await core.PrintToPdfAsync(path, null); }
        catch { return false; }
    }

    private void OnWindowCloseRequested(object? sender, object e)
    {
        Breadcrumbs.Note($"{Id} page asked to close itself");
        // After the callback returns: closing the tab disposes the view that is calling.
        AfterCallback(() =>
        {
            if (!_disposed)
                CloseRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    // When this tab last took a download over from the engine, and last left one to it: the
    // engine's own flyout is closed only for a download of ours (ClosesEngineFlyout).
    private DateTime _lastDownloadTakenUtc = DateTime.MinValue;
    private DateTime _lastDownloadLeftUtc = DateTime.MinValue;

    /// <summary>
    /// How long a download is held for a window to start listening: a tab moving between
    /// windows has no listener from the old window letting go until the new one takes it,
    /// which a slow wake of the tab beside it stretches to seconds.
    /// </summary>
    internal static readonly TimeSpan ListenerWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Keeps the engine's own save location and behaviour, but hides its download
    /// flyout: our downloads window replaces it, and two competing lists is worse
    /// than either alone. With nobody listening yet (a tab between windows), the download
    /// is held, by the engine's deferral, until a window takes the tab, for
    /// <see cref="ListenerWait"/> at most; then it is left to the engine's flyout rather
    /// than downloading with nothing saying so.
    /// </summary>
    private async void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        CoreWebView2Deferral? deferral = null;
        try
        {
            var listener = DownloadStarted;
            if (listener is null)
            {
                var core = Core;
                bool gone() => _disposed || !ReferenceEquals(Core, core);
                deferral = e.GetDeferral();
                listener = await WaitForListenerAsync(() => DownloadStarted, gone, ListenerWait, () => Task.Delay(100), () => DateTime.UtcNow);
                if (gone())
                {
                    // Discarded or closed while it waited: the engine has it, with the view.
                    DebugLog.WriteAlways($"download left to the engine ({Id}): the view went while it waited");
                    return;
                }
                if (listener is null)
                {
                    // Always written, without the address: the person saw the engine's flyout
                    // "sometimes" instead of ours, and this is one way it happens.
                    _lastDownloadLeftUtc = DateTime.UtcNow;
                    DebugLog.WriteAlways($"download left to the engine ({Id}): nothing was listening");
                    return;
                }
                DebugLog.WriteAlways($"a download waited for a window to listen ({Id})");
            }
            e.Handled = true;
            if (!listener(this, e.DownloadOperation))
            {
                e.Handled = false;
                _lastDownloadLeftUtc = DateTime.UtcNow;
                DebugLog.WriteAlways($"download left to the engine ({Id}): the window could not list it");
                return;
            }
            // Only once it is ours: a listener that refused or threw leaves it to the engine.
            _lastDownloadTakenUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            try { e.Handled = false; } catch { } // the engine's flyout rather than losing the file
            _lastDownloadLeftUtc = DateTime.UtcNow;
            DebugLog.WriteAlways($"download left to the engine ({Id}): {ex.GetType().Name}");
        }
        finally
        {
            // An async void: nothing may escape it, and a view gone while the download waited
            // can refuse this too.
            try
            {
                deferral?.Complete();
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways($"a held download could not be let go ({Id}): {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Waits for a listener to appear: asked at once, then after each <paramref name="delay"/>
    /// until it is there, <paramref name="stop"/> says to give up, or <paramref name="wait"/>
    /// has passed. Null when none came.
    /// </summary>
    internal static async Task<T?> WaitForListenerAsync<T>(Func<T?> get, Func<bool> stop, TimeSpan wait, Func<Task> delay, Func<DateTime> now)
        where T : class
    {
        var until = now() + wait;
        T? found;
        while ((found = get()) is null && !stop() && now() < until)
            await delay();
        return stop() ? null : found;
    }

    /// <summary>How long after taking a download over the engine's own flyout is taken to be about it.</summary>
    internal static readonly TimeSpan EngineFlyoutWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether the engine's own download flyout, just opened, is closed: when this tab took a
    /// download over a moment ago and has left none to the engine since, ours is showing it
    /// and the flyout is a second list of the same file. Any other time it is left open: it
    /// may be the only thing saying a file is downloading.
    /// </summary>
    internal static bool ClosesEngineFlyout(bool open, DateTime lastTakenUtc, DateTime lastLeftUtc, DateTime nowUtc)
        => open
           && nowUtc - lastTakenUtc >= TimeSpan.Zero && nowUtc - lastTakenUtc < EngineFlyoutWindow
           && lastLeftUtc < lastTakenUtc;

    /// <summary>
    /// What is done when the engine says its flyout opened, after its event has returned:
    /// asked again whether it is open (it may have shut by then), closed if it is about a
    /// download of ours, and either way written down. Answers what it did.
    /// </summary>
    internal static string CloseEngineFlyoutIfOurs(Func<bool> isOpen, DateTime lastTakenUtc, DateTime lastLeftUtc, DateTime nowUtc, Action close)
    {
        if (!isOpen())
            return "shut again by itself";
        if (!ClosesEngineFlyout(true, lastTakenUtc, lastLeftUtc, nowUtc))
            return "no download of ours, left open";
        close();
        return isOpen() ? "a download of ours, but it stayed open" : "a download of ours, closed";
    }

    private void OnDefaultDownloadDialogOpenChanged(object? sender, object e)
    {
        try
        {
            if (Core is not { IsDefaultDownloadDialogOpen: true })
                return;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            return;
        }
        // Not from inside the engine's own event: re-entering it there is what it throws on.
        AfterCallback(() =>
        {
            try
            {
                if (_disposed || Core is not { } core)
                    return;
                var now = DateTime.UtcNow;
                long since = _lastDownloadTakenUtc == DateTime.MinValue ? -1 : (long)(now - _lastDownloadTakenUtc).TotalSeconds;
                string did = CloseEngineFlyoutIfOurs(() => core.IsDefaultDownloadDialogOpen, _lastDownloadTakenUtc, _lastDownloadLeftUtc, now, core.CloseDefaultDownloadDialog);
                DebugLog.WriteAlways($"the engine's download flyout opened ({Id}); {did} (last download of ours {(since < 0 ? "never" : since + " s ago")})");
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways($"the engine's download flyout could not be closed ({Id}): {ex.GetType().Name}");
            }
        });
    }

    private void OnContainsFullScreenElementChanged(object? sender, object e)
        => FullScreenChanged?.Invoke(this, Core?.ContainsFullScreenElement ?? false);

    private void OnFindStatusChanged(object? sender, object e)
    {
        try
        {
            if (Core?.Find is { } find)
            {
                FindMatchCount = find.MatchCount;
                FindActiveMatch = find.ActiveMatchIndex;
            }
        }
        catch { }
        FindStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Hands this tab to another window's manager. The live WebView is reparented
    /// rather than recreated, so the page is not reloaded: scroll position, script
    /// state and half-filled forms all survive the move. Adding the control to the
    /// new host removes it from the old one.
    /// </summary>
    internal void TransferTo(TabManager newOwner)
    {
        _owner = newOwner;
        if (_webView is not null)
            newOwner.Host.Controls.Add(_webView);
        RefreshDialogMode();
        RefreshSound();
    }

    /// <summary>
    /// Puts page dialogs back in the hands of whoever owns the window now: answered by the
    /// tab itself in an agent's window, shown in the person's. Called when a tab moves
    /// between windows and when an agent's window becomes the person's. The engine reads
    /// the setting at the next navigation, so until then a dialog in what is now the
    /// person's window is asked of them by <see cref="AskPersonInstead"/>.
    /// Whether the window offers to save passwords goes the same way, for the same reason
    /// (<see cref="BrowserEnvironment.SavesPasswords"/>).
    /// </summary>
    internal void RefreshDialogMode()
    {
        if (Core is not { } core)
            return;
        try
        {
            bool agentWindow = _owner.IsAgentWindow();
            core.Settings.AreDefaultScriptDialogsEnabled = !agentWindow;
            core.Settings.IsPasswordAutosaveEnabled = BrowserEnvironment.SavesPasswords(_owner.Env.Settings, agentWindow);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            DebugLog.Write($"the dialog setting could not be changed: {ex.Message}");
        }
        // Google's chooser is watched in an agent's window only; see FedCmWatch.
        _ = RefreshFedCmAsync();
    }

    /// <summary>
    /// Drops the handlers the previous window attached, so a transferred tab stops
    /// feeding the window it came from. The new owner re-wires them on adoption.
    /// </summary>
    internal void DetachOwnerHandlers()
    {
        Updated = null;
        PageLoaded = null;
        WebViewKeyDown = null;
        CloseRequested = null;
        DownloadStarted = null;
        FindStatusChanged = null;
        FullScreenChanged = null;
        ViewBuildFailed = null;
        PageRequest = null;
        NotRespondingChanged = null;
        DiscardedAfterHang = null;
        // Whose choice it was is judged by the window the tab is in now.
        GoogleAccountChosen = null;
    }

    /// <summary>
    /// Raised when the engine could not start this tab's page.
    ///
    /// A failed build no longer throws, because the throw reached a tab click's async void
    /// handler and took the whole browser down. But swallowing it completely went too far
    /// the other way: the window was left blank with nothing anywhere saying why, and the
    /// "Gergur failed to start" dialog that used to catch this at launch could no longer
    /// see it. This is how the window finds out and says so.
    /// </summary>
    public event EventHandler? ViewBuildFailed;

    /// <summary>Why the last attempt to start this tab's page failed, or null if it did not.</summary>
    public string? LastBuildFailure { get; private set; }

    /// <summary>
    /// Points the tab at a url. False when the engine would not take it: a malformed url,
    /// or a tab with no view to navigate. Callers that only wanted the page changed can
    /// ignore that; the one that waits for the load needs it, because a navigation that
    /// never started never finishes either.
    /// </summary>
    public async Task<bool> NavigateAsync(string url)
    {
        await EnsureLiveAsync(navigateToStoredUrl: false);
        bool went = TryNavigateCore(url);
        // Only once the navigation actually went out. Recording it either way had /tabs
        // reporting a url the
        // tab was not on, and the session restore then opening that url on the next start.
        if (went)
            Url = url;
        if (State == TabState.Suspended)
            State = _webView?.Visible == true ? TabState.Active : TabState.Hidden;
        RaiseUpdated();
        return went;
    }

    /// <summary>
    /// Somebody waiting for a navigation to finish, and which navigation they meant.
    ///
    /// The id starts null and means "the next one to start", because the wait is set up
    /// before Navigate is called and the engine hands out the id after. Once stamped, only
    /// the navigation carrying that id can answer: the id survives redirects, so it stays
    /// the right one all the way to the page that actually loads.
    /// </summary>
    private sealed class LoadWaiter
    {
        public TaskCompletionSource<bool> Source { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ulong? NavigationId { get; set; }

        /// <summary>The url this call asked for, which is how its navigation is known.</summary>
        public string Url { get; init; } = "";
    }

    private readonly List<LoadWaiter> _awaitingLoad = new();

    /// <summary>
    /// The load this tab is in the middle of, if any. Guarded by the same lock as
    /// <see cref="_awaitingLoad"/>.
    ///
    /// A fact about the tab rather than about the caller, which is what the first two
    /// versions of this got wrong. Asking "did I have to build the view?" answers a
    /// different question from "has the page arrived?", and they come apart the moment
    /// anything else builds it first: activating a parked tab, or a click in the tab
    /// strip, issues the navigation and returns, and the next read saw a live view with
    /// nothing in it yet and answered 200 with the real url, the real title and an empty
    /// page. Anyone who wants the page waits on this, whoever started it.
    /// </summary>
    private TaskCompletionSource<bool>? _pendingLoad;

    /// <summary>
    /// Which navigation the pending load belongs to, or null for one that has been issued
    /// and not yet announced by the engine.
    ///
    /// Without this the pending load was navigation blind: the first NavigationCompleted
    /// to arrive cleared it, whichever navigation it belonged to. A tab still loading A,
    /// pointed at B, answers A's abort within milliseconds, so a read that was waiting for
    /// the page got A's text with B's url beside it. That is the worst shape this can take,
    /// because nothing about the answer says it is wrong.
    /// </summary>
    private ulong? _pendingLoadNavigationId;

    /// <summary>When it started, so a load that never completes stops counting as one.</summary>
    private DateTime _pendingLoadStartedUtc;

    /// <summary>
    /// Bumped every time a load is abandoned, so a wait can tell "the view went away while
    /// I was waiting" from "it went away and a new page has since started arriving".
    ///
    /// The flag alone made that a race: whether AwaitPageAsync saw an abandonment depended
    /// on whether the rebuilt tab had already called NoteNavigationStarted, which clears
    /// it. Both answers were defensible and which one you got was down to scheduling,
    /// which is not something to leave in a wait that has been wrong four passes running.
    /// </summary>
    private int _loadGeneration;

    /// <summary>
    /// The outstanding load to wait on, or null when the page is settled.
    ///
    /// A navigation that starts and never completes, which is what a link that turns into
    /// a download looks like, would otherwise leave the tab loading for the life of the
    /// view: every later read would find something to wait for and pay for it.
    ///
    /// The cutoff is deliberately far longer than any single wait. It used to be the same
    /// fifteen seconds a read waits, so a wait that ran its course found the property had
    /// gone null in the meantime and read that as "settled": the screenshot refusal for a
    /// page that never loaded turned back into a blank png at 200, which is the thing that
    /// endpoint exists to prevent. Nothing decides whether a page arrived by asking this
    /// afterwards; the wait reports what it saw.
    /// </summary>
    internal Task<bool>? PendingLoad
    {
        get
        {
            lock (_awaitingLoad)
            {
                if (_pendingLoad is null)
                    return null;
                if (DateTime.UtcNow - _pendingLoadStartedUtc > LongestRead)
                    return null;
                return _pendingLoad.Task;
            }
        }
    }

    /// <summary>
    /// A navigation has begun. <paramref name="navigationId"/> is null when it has been
    /// issued but not yet announced, which is the gap this used to answer reads in.
    /// </summary>
    internal void NoteNavigationStarted(ulong? navigationId)
    {
        TaskCompletionSource<bool>? superseded = null;
        lock (_awaitingLoad)
        {
            if (_pendingLoad is not null && _pendingLoadNavigationId is null && navigationId is not null)
            {
                // The one we issued, now announced. Same load, and it keeps its start time
                // so a slow announcement does not buy it a fresh deadline.
                _pendingLoadNavigationId = navigationId;
                return;
            }

            if (_pendingLoad is not null && navigationId is not null
                && _pendingLoadNavigationId is { } current && current != navigationId)
            {
                // A different navigation took over. Whoever was waiting for the old one is
                // told it did not finish rather than left to time out.
                superseded = _pendingLoad;
                _pendingLoad = null;
            }

            _pendingLoad ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingLoadNavigationId = navigationId;
            _pendingLoadStartedUtc = DateTime.UtcNow;
        }
        superseded?.TrySetResult(false);
    }

    /// <summary>A navigation has finished. Only the one the tab is waiting on counts.</summary>
    internal void NoteNavigationFinished(ulong navigationId, bool success)
    {
        TaskCompletionSource<bool>? finished = null;
        lock (_awaitingLoad)
        {
            if (_pendingLoad is not null && _pendingLoadNavigationId == navigationId)
            {
                finished = _pendingLoad;
                _pendingLoad = null;
                _pendingLoadNavigationId = null;
            }
        }
        finished?.TrySetResult(success);
    }

    /// <summary>Nothing is loading any more, because there is nothing to load it.</summary>
    internal void AbandonPendingLoad()
    {
        TaskCompletionSource<bool>? finished;
        lock (_awaitingLoad)
        {
            finished = _pendingLoad;
            _pendingLoad = null;
            _pendingLoadNavigationId = null;
            _loadGeneration++;
        }
        finished?.TrySetResult(false);
    }

    /// <summary>How many times a load has been abandoned. Read either side of a wait.</summary>
    internal int LoadGeneration
    {
        get { lock (_awaitingLoad) return _loadGeneration; }
    }

    /// <summary>True while the tab has a load outstanding. For tests.</summary>
    internal bool IsLoading => PendingLoad is not null;

    /// <summary>
    /// An engine call with a deadline on it.
    ///
    /// None of WebView2's calls time out by themselves, and a page whose main thread is
    /// blocked never answers any of them. Without this a single "while (true)" in a page
    /// held an http request, its stream and its task for the life of the process, and the
    /// next read of that tab joined it.
    /// </summary>
    internal static async Task<(T Value, bool InTime)> WithBudget<T>(
        Task<T> work, TimeSpan budget, T whenLate)
    {
        if (budget <= TimeSpan.Zero)
        {
            Ignore(work);
            return (whenLate, false);
        }

        using var giveUp = new CancellationTokenSource();
        var finished = await Task.WhenAny(work, Task.Delay(budget, giveUp.Token));
        giveUp.Cancel();
        if (finished != work)
        {
            Ignore(work);
            return (whenLate, false);
        }

        // Observed either way: an engine call that faulted must not go unhandled.
        try
        {
            return (await work, true);
        }
        catch (Exception ex)
        {
            DebugLog.Write($"engine call failed: {ex.Message}");
            return (whenLate, false);
        }
    }

    /// <summary>
    /// Watches a task nobody is waiting for any more, so a fault after the deadline does
    /// not surface as an UnobservedTaskException. The comment above claimed this was
    /// happening; it was not.
    /// </summary>
    private static void Ignore(Task work)
        => _ = work.ContinueWith(finished => { _ = finished.Exception; }, TaskScheduler.Default);

    /// <summary>What is left of a budget, never negative.</summary>
    internal static TimeSpan Remaining(DateTime deadlineUtc)
    {
        var left = deadlineUtc - DateTime.UtcNow;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>
    /// Navigates and comes back when that page has loaded, or when the wait runs out.
    ///
    /// Without this the only way to know a page was ready was to sleep and hope, and a
    /// sleep that is too short reads as a broken page: a run here reported a video player
    /// wedged when it had simply not started yet, and that nearly went in as a finding.
    /// Returns whether the load actually completed, so "it timed out" and "it loaded" are
    /// not the same answer.
    ///
    /// It answers about the navigation it asked for and no other, and it knows which one
    /// that is by the url it asked for. Two earlier versions of this got it wrong in ways
    /// that never look like an error. Releasing on any NavigationCompleted meant that, for
    /// a tab still loading page A, asking for B aborted A, the abort completed first, and
    /// the call reported "did not load" in milliseconds while B loaded perfectly; the
    /// other way round, A finishing just after B was asked for reported "loaded", and the
    /// agent read page A convinced it was B. Claiming "the next navigation to start" then
    /// went wrong the same way: right after /open the engine has queued A but not yet
    /// raised NavigationStarting for it, so the wait for B claimed A's navigation and
    /// answered about A's abort.
    ///
    /// Matching on the url means a navigation this call did not ask for cannot answer it.
    /// The cost is that an unmatched navigation leaves the waiter to time out, which is
    /// slow but honest; a wrong answer is neither.
    /// </summary>
    public async Task<bool?> NavigateAndWaitAsync(string url, TimeSpan timeout)
    {
        // Started before the navigation, because building a view for a discarded tab can
        // take seconds and used to come out of nobody's budget: over MCP the timeout is
        // capped on the assumption that nothing precedes the wait, so a cold engine start
        // pushed the whole call past it and the answer arrived as "abandoned".
        var deadline = DateTime.UtcNow + timeout;

        // Before the waiter is registered, not after. NavigateAsync builds the view when
        // there is none, and clearing up after a failed build answers everyone waiting on
        // the tab: this call's own waiter was completed with false, the rebuild then
        // succeeded, the page arrived, and the endpoint reported loaded:false for a page
        // that was sitting right there.
        //
        // Bounded by the same deadline as everything else here. EnsureCoreWebView2Async
        // has no timeout of its own, so an unbounded wait held a plain http request for
        // good, and the caller's timeout only started counting after the build.
        var building = EnsureLiveAsync(navigateToStoredUrl: false);
        var (_, built) = await WithBudget(
            building.ContinueWith(finished => finished.IsCompleted, TaskScheduler.Default),
            Remaining(deadline),
            false);
        // Not when the build has landed since the wait gave up. Both finish on the UI
        // queue, so a build that completes after the budget's timer fires but before this
        // runs looked unfinished here, and the held navigation then saw a finished build
        // and dropped itself: the view came up blank under the old url and title.
        if (!built && !building.IsCompleted)
        {
            // Slow rather than failed: the build carries on after this call gives up. It was
            // started with nothing to navigate to, so without this the view came up on
            // about:blank while the tab still claimed its old url and title, and a later
            // /page read that as an empty page: the wrong answer this file works hardest
            // to avoid. So the navigation is kept for when the view arrives, unless
            // somebody has navigated the tab elsewhere in the meantime.
            NavigateWhenBuilt(building, url);
            return false;
        }
        if (_webView is null)
            return false;

        var waiter = new LoadWaiter { Url = url };
        lock (_awaitingLoad)
            _awaitingLoad.Add(waiter);

        try
        {
            // A url the engine will not take never raises NavigationStarting, so without
            // this the call would sit out its whole timeout, up to two minutes of a held
            // connection, to report a load that was never attempted. Null rather than
            // false, because "that url is no good" and "that page was slow" are different
            // answers and the caller can only act on the first.
            if (!await NavigateAsync(url))
                return null;

            // Cancelled as soon as the real answer arrives: an uncancelled timer and its
            // continuation stay alive for the whole timeout, which is up to two minutes
            // per call on a browser that is meant to be frugal.
            var left = Remaining(deadline);
            if (left <= TimeSpan.Zero)
                return false;

            using var giveUp = new CancellationTokenSource();
            var finished = await Task.WhenAny(waiter.Source.Task, Task.Delay(left, giveUp.Token));
            giveUp.Cancel();
            return finished == waiter.Source.Task && waiter.Source.Task.Result;
        }
        finally
        {
            lock (_awaitingLoad)
                _awaitingLoad.Remove(waiter);
        }
    }

    /// <summary>
    /// Hands the navigation that just started to the one call that asked for that url.
    ///
    /// The first unclaimed match only, so two waits on the same tab do not both claim the
    /// first navigation and then both answer about it. Oldest first, which pairs them in
    /// the order they were asked for when two calls want the same page.
    /// </summary>
    private void StampLoadWaiters(ulong navigationId, string uri)
    {
        lock (_awaitingLoad)
        {
            int at = ClaimIndex(_awaitingLoad.Select(w => (w.NavigationId, w.Url)).ToList(), uri);
            if (at >= 0)
                _awaitingLoad[at].NavigationId = navigationId;
        }
    }

    /// <summary>
    /// Which waiter a starting navigation belongs to, or -1 for nobody.
    ///
    /// Pulled out as a function over plain values because this is where both earlier
    /// versions of this bug lived, and neither could be tested while it was tangled up in
    /// a live WebView2. The rule: the first waiter, in the order the calls arrived, that
    /// asked for this url and has not already been given a navigation.
    /// </summary>
    internal static int ClaimIndex(IReadOnlyList<(ulong? NavigationId, string Url)> waiters, string startedUri)
    {
        for (int i = 0; i < waiters.Count; i++)
        {
            if (waiters[i].NavigationId is null && SameTarget(waiters[i].Url, startedUri))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Whether a navigation that started is the one somebody asked for. The engine hands
    /// back a normalised url, so "https://example.com" comes back as "https://example.com/"
    /// and a plain string comparison would miss its own navigation on nearly every call.
    /// </summary>
    internal static bool SameTarget(string wanted, string started)
    {
        if (string.Equals(wanted, started, StringComparison.Ordinal))
            return true;
        if (!Uri.TryCreate(wanted, UriKind.Absolute, out var a)
            || !Uri.TryCreate(started, UriKind.Absolute, out var b))
            return false;

        // Compared piece by piece rather than through AbsoluteUri, which keeps the unicode
        // host while the engine always reports punycode: navigating to "https://bucher.de"
        // with an umlaut announced itself as xn--, matched nothing, and the wait sat out
        // its whole timeout to report a page that had loaded perfectly.
        //
        // Scheme and host are case insensitive; the path is not, on most servers.
        // A file url has no host, and Windows paths are not case sensitive, so the
        // drive letter alone would otherwise decide that a page is a different page.
        var comparison = a.IsFile ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port
            && string.Equals(a.PathAndQuery, b.PathAndQuery, comparison)
            // A trailing "#" comes back as the fragment "#" from one side and "" from
            // the other, and they are the same page.
            && string.Equals(a.Fragment.TrimEnd('#'), b.Fragment.TrimEnd('#'), StringComparison.Ordinal);
    }

    /// <summary>Answers only the people who were waiting for this navigation.</summary>
    private void ReleaseLoadWaiters(ulong navigationId, bool success)
    {
        LoadWaiter[] theirs;
        lock (_awaitingLoad)
        {
            theirs = _awaitingLoad.Where(w => w.NavigationId == navigationId).ToArray();
            foreach (var waiter in theirs)
                _awaitingLoad.Remove(waiter);
        }
        foreach (var waiter in theirs)
            waiter.Source.TrySetResult(success);
    }

    /// <summary>
    /// Nothing is going to load now, so say so rather than leaving every waiter to burn
    /// its full timeout. For a tab being discarded, closed, or whose renderer died.
    /// </summary>
    private void AbandonLoadWaiters()
    {
        LoadWaiter[] waiting;
        lock (_awaitingLoad)
        {
            waiting = _awaitingLoad.ToArray();
            _awaitingLoad.Clear();
        }
        foreach (var waiter in waiting)
            waiter.Source.TrySetResult(false);
    }

    /// <summary>Whether the navigation actually went out to the engine.</summary>
    private bool TryNavigateCore(string url)
    {
        var core = Core;
        if (core is null)
            return false;
        try
        {
            core.Navigate(url);
            NoteNavigationStarted(null);
            return true;
        }
        catch (ArgumentException)
        {
            return false; // malformed url: leave the page as it is
        }
    }

    /// <summary>The least time a round of the page wait can take, so it cannot spin.</summary>
    internal static readonly TimeSpan RoundFloor = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// How many rounds the last page wait took. Counted because wall time alone does not
    /// pin the floor: a wait that spins 1.6 million times still finishes inside its
    /// deadline, and the 227 MB of timers it allocates on the way is what the floor is
    /// there to prevent.
    /// </summary>
    internal int LastWaitRounds { get; private set; }

    /// <summary>The longest a read will wait for an outstanding page load.</summary>
    internal static readonly TimeSpan WakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The longest a single read can hold a tab awake.
    ///
    /// The engine calls a read makes have no timeout of their own: a page whose main
    /// thread is wedged never resolves ExecuteScriptAsync, so without this the counter
    /// below would never come back down and that tab would be pinned awake for the life
    /// of the process. In a browser whose whole point is being frugal, a fix for a flaky
    /// evaluation must not cost a permanently live renderer.
    /// </summary>
    private static readonly TimeSpan LongestRead = TimeSpan.FromMinutes(2);

    private int _reading;
    private long _readingSinceTicks;

    internal void BeginRead()
    {
        Interlocked.Increment(ref _reading);
        // Every read, not just the first. Stamping only on the transition meant that once
        // one read had aged out, every later read on that tab was unprotected: a wedged
        // /page holds the counter above zero for good, so a long /eval started afterwards
        // was frozen underneath itself, which is the exact failure the counter is for.
        Interlocked.Exchange(ref _readingSinceTicks, DateTime.UtcNow.Ticks);
    }

    internal void EndRead()
    {
        if (Interlocked.Decrement(ref _reading) <= 0)
            Interlocked.Exchange(ref _readingSinceTicks, 0);
        // Stamped at the end as well as the start: the tab was in use for the whole call,
        // and a long evaluation must not look idle from the moment it began.
        LastActiveUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// True while something is reading this tab and it must not be frozen. Ages out, so a
    /// read that can never finish stops holding the tab open.
    /// </summary>
    internal bool IsBeingRead
    {
        get
        {
            if (Volatile.Read(ref _reading) <= 0)
                return false;
            long since = Interlocked.Read(ref _readingSinceTicks);
            return since != 0 && DateTime.UtcNow.Ticks - since < LongestRead.Ticks;
        }
    }

    /// <summary>
    /// Waits for whatever page is on its way, touching no view at all.
    ///
    /// Split out from the wake so it can be exercised on a bare Tab. This is the third
    /// consecutive review to find a defect in this wait, every one of them a wrong answer
    /// rather than a crash, and the project's own precedent for that is ClaimIndex: pull
    /// the decision out to where a test can reach it.
    ///
    /// True means a page settled. False means the wait ran out, or the view went away
    /// underneath it. A navigation that failed still counts as settled, because the engine
    /// paints an error page and that is a real frame to read or photograph.
    /// </summary>
    internal async Task<bool> AwaitPageAsync(DateTime deadlineUtc)
    {
        // Sampled before the loop even looks for a load. Reading it after meant an
        // abandonment landing between the two reads bumped the counter before it was
        // taken, so the comparison saw no change, the loop rounded, found nothing pending
        // and reported a page for a view that had gone: the original bug with a narrower
        // window. Both fields are lock guarded because cross thread use is expected here.
        int generation = LoadGeneration;
        LastWaitRounds = 0;

        while (PendingLoad is { } loading)
        {
            LastWaitRounds++;
            var left = Remaining(deadlineUtc);
            if (left <= TimeSpan.Zero)
                return false;

            using var giveUp = new CancellationTokenSource();
            var finished = await Task.WhenAny(loading, Task.Delay(left, giveUp.Token));
            giveUp.Cancel();
            if (finished != loading)
                return false;

            // The task completes for three different reasons and only one of them is
            // "no page is coming": the view went away underneath this wait.
            if (LoadGeneration != generation)
                return false;

            // Otherwise it settled. Round again, because a navigation that superseded
            // this one will have installed a new load, and ending here would refuse a
            // tab that was a moment from being perfectly fine.
            //
            // With a floor under each round, because a page can supersede its own
            // navigation as fast as the engine will take them: measured at 1.6 million
            // rounds and 227 MB of timers in 300ms against a synthetic churn. Real pages
            // cannot go that fast, but a loop whose cost depends on how fast something
            // else misbehaves is not one to leave unbounded.
            var settle = Remaining(deadlineUtc);
            if (settle > TimeSpan.Zero)
                await Task.Delay(settle < RoundFloor ? settle : RoundFloor);
        }
        return true;
    }

    /// <summary>
    /// Wakes the tab and waits for whatever page is on its way, without reading anything.
    ///
    /// For a caller that needs the page there before it does its own thing, which for a
    /// screenshot means before the engine is asked to photograph it. False when the wait
    /// ran out and the page is still not settled, so an empty frame is reported rather
    /// than served.
    /// </summary>
    public async Task<bool> WaitForPageAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        BeginRead();
        try
        {
            // What the wait saw, not what a property says afterwards.
            return await WakeAsync(deadline);
        }
        finally
        {
            EndRead();
        }
    }

    /// <summary>
    /// Brings a parked tab back far enough to be read from, and waits for its page, all
    /// inside <paramref name="deadlineUtc"/>.
    ///
    /// The deadline is the caller's whole budget, not another one on top of it. Waiting
    /// up to fifteen seconds here and then letting the caller wait its own fifteen meant
    /// a screenshot of a wedged page took thirty, which is past the twenty an MCP tool
    /// call is given, so the honest refusal turned into "the tool call was abandoned".
    /// A wake has to come out of the budget rather than be added to it.
    ///
    /// Two different sleeps. A suspended tab still has its page and only needs resuming.
    /// A discarded tab has no view at all, and building one issues the navigation without
    /// waiting for it. Either way what a reader needs is the page, so this waits on the
    /// tab's outstanding load rather than on anything about how it got there.
    /// </summary>
    private async Task<bool> WakeAsync(DateTime deadlineUtc)
    {
        try
        {
            // Bounded like every other engine call. EnsureCoreWebView2Async has no timeout
            // of its own, so a hang there held a plain http request, its stream and its
            // task for the life of the process, and the deadline this method was given
            // meant nothing.
            var (_, inTime) = await WithBudget(
                EnsureLiveAsync().ContinueWith(finished => finished.IsCompleted, TaskScheduler.Default),
                Remaining(deadlineUtc),
                false);
            // The build no longer reports failure by faulting, because that task is
            // awaited from a tab click and there is nothing above it to catch. A view or
            // no view is the answer.
            if (!inTime || _webView is null)
                return false;

            if (State == TabState.Suspended)
            {
                try
                {
                    Core?.Resume();
                    State = _webView?.Visible == true ? TabState.Active : TabState.Hidden;
                    RaiseUpdated();
                }
                catch (Exception ex)
                {
                    // Logged rather than swallowed: a view that will not resume hands the
                    // caller a frozen frame, and a stale frame is not noticed anywhere.
                    DebugLog.Write($"Resume failed url={Url}: {ex.Message}");
                }
            }

            // Whoever started it. Nothing to wait for when the page is settled, or when
            // the navigation was never issued because the engine would not take the url.
            return await AwaitPageAsync(deadlineUtc);
        }
        finally
        {
            LastActiveUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Runs JS in the page (agent API). Wakes the tab if it was parked.</summary>
    public async Task<string> ExecuteScriptAsync(string js)
        => (await ReadScriptAsync(js, WakeTimeout)).Result;

    /// <summary>
    /// Whether there is anything worth reading: a view to ask, and a page that arrived.
    ///
    /// The same two terms as <see cref="WorthCapturing"/> and pulled out for the same
    /// reason: the second one cannot be reached from a test through the method itself,
    /// because a tab with no view answers at the first, and a mutation that dropped it
    /// left every test green.
    /// </summary>
    internal static bool Readable(bool hasView, bool pageArrived) => hasView && pageArrived;

    /// <summary>
    /// Runs script and says whether the tab actually had a page to run it against.
    ///
    /// Ready comes back rather than being dropped, which is what /page and /html did with
    /// it: a tab still loading after fifteen seconds answered 200 with the real url, the
    /// real title and empty text, and nothing in that says it is wrong. CLAUDE.md points
    /// at /page as the read that disturbs nothing, so it is the one most likely to be
    /// believed.
    /// </summary>
    public async Task<(string Result, bool Ready)> ReadScriptAsync(string js, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        BeginRead();
        try
        {
            bool ready = await WakeAsync(deadline);
            var core = Core;
            if (!Readable(core is not null, ready))
                return ("null", false);
            RefuseOwnPage();

            var (result, inTime) = await WithBudget(core!.ExecuteScriptAsync(js), Remaining(deadline), "null");
            return (result ?? "null", inTime);
        }
        finally
        {
            EndRead();
        }
    }

    /// <summary>
    /// Answers a waiting evaluation with a failure, if it is still waiting.
    ///
    /// For the fire and forget call that starts a script: when that fails asynchronously
    /// the caller used to sit out the whole timeout and then be told the script "did not
    /// settle", rather than what actually went wrong.
    /// </summary>
    internal bool FailAwaited(string token, string why)
    {
        TaskCompletionSource<string>? pending;
        lock (_awaitedScripts)
        {
            if (!_awaitedScripts.Remove(token, out pending))
                return false;
        }
        return pending.TrySetResult(Failed(why));
    }

    /// <summary>Registers a waiting evaluation. For tests; the real one is made inline.</summary>
    internal void AwaitScript(string token, TaskCompletionSource<string> waiting)
    {
        lock (_awaitedScripts)
            _awaitedScripts[token] = waiting;
    }

    /// <summary>Scripts whose result is still being waited for, by the token handed to the page.</summary>
    private readonly Dictionary<string, TaskCompletionSource<string>> _awaitedScripts = new();

    /// <summary>
    /// What the probe answers when the source parsed as an expression. One constant, so
    /// that changing the spelling in the script and forgetting the comparison cannot
    /// leave every evaluation quietly taking the non-awaiting path with every test green.
    /// </summary>
    internal const string ExpressionMarker = "GERGUR_EXPR";

    /// <summary>The marker as ExecuteScriptAsync hands it back: JSON, so quoted.</summary>
    internal const string ExpressionMarkerJson = "\"" + ExpressionMarker + "\"";

    private void CompleteAwaitedScript(string payload)
    {
        int split = payload.IndexOf(':');
        if (split <= 0)
            return;
        string token = payload[..split];
        string json = payload[(split + 1)..];
        TaskCompletionSource<string>? waiting;
        lock (_awaitedScripts)
        {
            if (!_awaitedScripts.Remove(token, out waiting))
                return;
        }

        // This string goes straight out as an application/json body, and it came from the
        // page. The wrapper builds it with JSON.stringify, but a page can replace
        // JSON.stringify, and a page that hooks postMessage can read the token out of the
        // wrapper's own call and answer in its place. Parsing it here is what keeps a
        // 200 application/json from carrying something that is not json.
        if (!IsEnvelope(json))
        {
            waiting.TrySetResult(Failed("the page returned an unreadable result"));
            return;
        }
        waiting.TrySetResult(json);
    }

    /// <summary>
    /// Whether the page's reply is the shape this promises its callers, rather than just
    /// valid json. A page that hooks postMessage can answer anything at all, and "123" is
    /// perfectly good json that no caller reading {ok, result} can use.
    /// </summary>
    internal static bool IsEnvelope(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ok", out var ok)
                && ok.ValueKind is JsonValueKind.True or JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Tells everyone still waiting on a script that no answer is coming. For a view that
    /// is going away: without it each one sits out its whole timeout for nothing.
    /// </summary>
    private void AbandonAwaitedScripts(string why)
    {
        TaskCompletionSource<string>[] waiting;
        lock (_awaitedScripts)
        {
            waiting = _awaitedScripts.Values.ToArray();
            _awaitedScripts.Clear();
        }
        foreach (var one in waiting)
            one.TrySetResult(Failed(why));
    }

    /// <summary>
    /// A script that parses <paramref name="js"/> as an expression without running it:
    /// the source goes inside a function nothing calls, so either the whole script fails
    /// to parse or it did not need the other path. Answers <see cref="ExpressionMarker"/>
    /// when it parsed.
    ///
    /// The source gets a line to itself here and in the wrapper, because an expression
    /// ending in a // comment would otherwise swallow the tokens that close the function
    /// it was pasted into, and a perfectly good expression would look like statements.
    ///
    /// A well formed expression cannot run here. A deliberately unbalanced one can: close
    /// the brackets yourself and the rest of the source lands in the probe's own body,
    /// where it runs, and then runs again in the wrapper. That is not an escalation, since
    /// anyone calling this already has arbitrary JavaScript in the page, but it is why
    /// this says "a well formed expression" rather than "nothing".
    /// </summary>
    internal static string ExpressionProbe(string js)
        => "(function () { function unused() { return (\n"
            + js
            + "\n); } return " + ExpressionMarkerJson + "; })()";

    /// <summary>
    /// The expression, awaited in the page, posting its result back on the channel the
    /// error reporter already uses. Shaped so a rejected promise and a thrown error read
    /// the same way rather than one of them disappearing.
    /// </summary>
    internal static string AwaitingWrapper(string js, string token) => $$"""
        (function () {
            var token = {{JsonSerializer.Serialize(token)}};
            function reply(payload) {
                try {
                    window.chrome.webview.postMessage("GERGUR_EVAL:" + token + ":" + JSON.stringify(payload));
                } catch (e) {
                    try {
                        window.chrome.webview.postMessage(
                            "GERGUR_EVAL:" + token + ":{\"ok\":false,\"error\":\"the result could not be serialised\"}");
                    } catch (ignored) { }
                }
            }
            try {
                Promise.resolve((function () { return (
        {{js}}
                ); })()).then(
                    function (value) { reply({ ok: true, result: value === undefined ? null : value }); },
                    function (error) { reply({ ok: false, error: String(error) }); });
            } catch (error) {
                reply({ ok: false, error: String(error) });
            }
        })()
        """;

    /// <summary>
    /// Runs script and waits for its result, a promise included.
    ///
    /// ExecuteScriptAsync hands back the JSON of the expression, and the JSON of a promise
    /// is "{}". Anything asynchronous therefore came back as an empty object, and the way
    /// round it was to park the answer on a global and poll for it from outside, which is
    /// a lot of scaffolding to write again every time. So the script is wrapped, awaited
    /// in the page, and the result posted back on the channel the error reporter already
    /// uses.
    ///
    /// Only an expression can be wrapped that way. A script of several statements is a
    /// syntax error inside "return (...)", and ExecuteScriptAsync has always accepted one
    /// and answered with its completion value, so those are run as before rather than
    /// broken in the name of awaiting them. They get the same shape and the same error
    /// channel, which they did not have at first: the plain ExecuteScriptAsync reports a
    /// thrown error and the value null identically, so a TypeError came back as
    /// {"ok": true, "result": null} and read as a page that simply had nothing to say.
    ///
    /// Which of the two a script is gets decided by parsing it and not running it, so a
    /// script that turns out to need the other path has had no chance to do anything
    /// twice. Guessing from the text would be quicker and would eventually run somebody's
    /// fetch twice.
    ///
    /// The shape is always {"ok": true, "result": ...} or {"ok": false, "error": "..."},
    /// so a rejected promise and a thrown error read the same way rather than one of them
    /// disappearing, and "result" is still the name it had.
    /// </summary>
    public async Task<string> ExecuteScriptAwaitingAsync(string js, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        BeginRead();
        try
        {
            await WakeAsync(deadline);

            // What is left of the caller's budget, not a second one: the wake and the
            // settle used to be a timeout each, so /eval could take 33 seconds against
            // an 18 second cap. And if the wake spent all of it, say so rather than
            // running the script and then reporting that it "did not settle within 0s",
            // which is both untrue and hides that the side effects already happened.
            var left = Remaining(deadline);
            if (left <= TimeSpan.Zero)
                return Failed("the tab did not finish waking within the time allowed");
            return await EvaluateAsync(js, left);
        }
        finally
        {
            EndRead();
        }
    }

    private async Task<string> EvaluateAsync(string js, TimeSpan timeout)
    {
        if (Core is null)
            return Failed("the tab has no view");
        // Before the probe, which runs the agent's source too. Outside every try below, so the
        // refusal reaches the agent server as a 403 rather than a quiet "could not run that".
        RefuseOwnPage();

        var deadline = DateTime.UtcNow + timeout;

        string parsed;
        try
        {
            // Bounded: a page whose main thread is blocked never answers this, and the
            // timeout further down was never reached because this is awaited first. One
            // "while (true)" held the request for the life of the process, and so did
            // every later read of that tab.
            var (probed, inTime) = await WithBudget(
                Core.ExecuteScriptAsync(ExpressionProbe(js)), Remaining(deadline), "");
            if (!inTime)
                return Failed($"the page did not answer within {timeout.TotalSeconds:0.#}s");
            parsed = probed;
        }
        catch (Exception ex)
        {
            DebugLog.Write($"eval probe failed url={Url}: {ex}");
            return Failed("the page could not be asked to run that");
        }

        if (parsed != ExpressionMarkerJson)
        {
            // Statements, or something the page would not parse either way. Run it as it
            // has always been run, but with the result form that can tell a thrown error
            // from the value null: the plain ExecuteScriptAsync reports both as "null",
            // so a TypeError came back as {"ok": true, "result": null} and an agent read
            // a broken script as a page that answered nothing.
            var core = Core;
            if (core is null)
                return Failed("the tab was closed while the script was running");
            // Again: the probe's await was long enough for the tab to arrive at one.
            RefuseOwnPage();
            try
            {
                var (outcome, inTime) = await WithBudget(
                    core.ExecuteScriptWithResultAsync(js), Remaining(deadline), null!);
                if (!inTime || outcome is null)
                    return Failed($"the page did not answer within {timeout.TotalSeconds:0.#}s");
                if (!outcome.Succeeded)
                    // The one exception message worth returning: it is the page's own
                    // error text, which is the point of asking.
                    return Failed(outcome.Exception?.Message ?? "the script did not run");
                return Succeeded(outcome.ResultAsJson);
            }
            catch (Exception ex)
            {
                DebugLog.Write($"eval failed url={Url}: {ex}");
                return Failed("the page could not be asked to run that");
            }
        }

        // And here for the expression path, after the probe's await and before anything is
        // registered, so a refusal leaves nothing waiting behind it.
        RefuseOwnPage();
        string token = Guid.NewGuid().ToString("n")[..12];
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_awaitedScripts)
            _awaitedScripts[token] = waiting;

        try
        {
            var live = Core;
            if (live is null)
                throw new InvalidOperationException("the tab was closed while the script was running");

            // Deliberately not awaited. The wrapper runs the expression synchronously, so
            // a script that blocks the renderer never returns from this call and the
            // timeout below was never reached: over plain http the request was held open
            // for good. The answer comes back by postMessage, so the wait is the only
            // thing that needs to happen here.
            _ = live.ExecuteScriptAsync(AwaitingWrapper(js, token)).ContinueWith(
                run =>
                {
                    if (run.Exception is not { } failed)
                        return;
                    DebugLog.Write($"eval wrapper failed url={Url}: {failed.GetBaseException().Message}");
                    // Answered rather than left to time out: without this a wrapper that
                    // failed asynchronously reported "did not settle" fifteen seconds
                    // later instead of saying what went wrong.
                    FailAwaited(token, "the page could not be asked to run that");
                },
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Abandon(token);
            DebugLog.Write($"eval could not start url={Url}: {ex}");
            return Failed("the page could not be asked to run that");
        }

        // What is left of the budget, not the whole of it again. The probe above can spend
        // most of it on a slow page, and handing the settle a fresh full timeout meant a
        // call capped at eighteen seconds could run for thirty five, then report a number
        // that understated the wait by half.
        var settleIn = Remaining(deadline);

        // Cancelled the moment the page answers, so the timer and its continuation do not
        // outlive the call by up to two minutes.
        using var giveUp = new CancellationTokenSource();
        var finished = await Task.WhenAny(waiting.Task, Task.Delay(settleIn, giveUp.Token));
        giveUp.Cancel();
        if (finished != waiting.Task)
        {
            Abandon(token);
            return Failed($"the script did not settle within {timeout.TotalSeconds:0.#}s");
        }
        return waiting.Task.Result;

        void Abandon(string abandoned)
        {
            lock (_awaitedScripts)
                _awaitedScripts.Remove(abandoned);
        }
    }

    /// <summary>
    /// The one shape /eval answers in. Built in four places before this, which is four
    /// chances for one of them to drift into a different set of keys.
    /// </summary>
    internal static string Succeeded(string resultAsJson)
        => "{\"ok\":true,\"result\":" + (string.IsNullOrEmpty(resultAsJson) ? "null" : resultAsJson) + "}";

    /// <summary>The same shape, for everything that went wrong.</summary>
    internal static string Failed(string why)
        => JsonSerializer.Serialize(new { ok = false, error = why });

    /// <summary>
    /// Whether there is anything worth photographing: a view to ask, and a page that
    /// actually arrived.
    ///
    /// Two terms and an and, pulled out because the second one cannot be reached from a
    /// test otherwise: a tab with no view answers at the first term, and giving one a view
    /// needs a real engine. It was dropped once already, and a mutation that dropped it
    /// again left every test green, which is the whole reason this is a function.
    /// </summary>
    internal static bool WorthCapturing(bool hasView, bool pageArrived) => hasView && pageArrived;

    /// <summary>
    /// PNG of the rendered page, within a budget shared with whatever waited before it,
    /// and whether there was a page to photograph.
    ///
    /// Ready comes back rather than being thrown away, because the wake in here is the
    /// last thing between the caller and the shutter: a renderer that died during the
    /// preceding wait gets its view rebuilt here, the rebuild does not finish inside the
    /// budget, and photographing anyway produced a blank png served as a perfectly good
    /// 200, which is the one outcome this whole path exists to avoid.
    /// </summary>
    public async Task<(byte[] Png, bool Ready)> CaptureScreenshotAsync(TimeSpan budget)
    {
        if (budget < TimeSpan.Zero)
            budget = TimeSpan.Zero;

        // Once, at the top. Recomputing it after the wake gave the capture a fresh full
        // budget instead of the remainder, because Remaining(UtcNow + budget) is just
        // budget again: the wake could burn fifteen seconds rebuilding a view and the
        // capture would then be handed fifteen more, which is the "the tool call was
        // abandoned" regression this same request already has on record as fixed.
        var deadline = DateTime.UtcNow + budget;

        BeginRead();
        try
        {
            bool ready = await WakeAsync(deadline);
            var core = Core;
            if (!WorthCapturing(core is not null, ready))
                return ([], false);
            RefuseOwnPage();

            var (png, inTime) = await WithBudget(
                CaptureAsync(core!), Remaining(deadline), Array.Empty<byte>());
            return (png, inTime);
        }
        finally
        {
            EndRead();
        }
    }

    private static async Task<byte[]> CaptureAsync(CoreWebView2 core)
    {
        using var stream = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        return stream.ToArray();
    }

    /// <summary>
    /// A small JPEG of what the tab last drew, for the agents page to show the person, or
    /// null when there is nothing to take without disturbing it: no view, a tab asleep, one
    /// of the browser's own pages, or a capture that did not come back within the budget.
    ///
    /// Unlike <see cref="CaptureScreenshotAsync"/> it never wakes the tab or waits for its
    /// page, and does not count as using it, so a page watching an agent's tabs every few
    /// seconds does not keep a sleeping one awake or hold a frozen one up.
    /// </summary>
    internal async Task<byte[]?> CaptureThumbnailAsync(int maxWidth, TimeSpan budget)
    {
        if (State is TabState.Suspended or TabState.Discarded || Core is not { } core)
            return null;
        if (RefusalFor(Url, _navigationUnderWay?.Uri, CommittedUrl) is not null)
            return null;
        byte[] jpeg;
        try
        {
            var (bytes, inTime) = await WithBudget(CaptureJpegAsync(core), budget, Array.Empty<byte>());
            if (!inTime || bytes.Length == 0)
                return null;
            jpeg = bytes;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            return null;   // the view went, or the engine would not capture it now
        }
        return await Task.Run(() => Shrink(jpeg, maxWidth));
    }

    private static async Task<byte[]> CaptureJpegAsync(CoreWebView2 core)
    {
        using var stream = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
        return stream.ToArray();
    }

    /// <summary>An image made at most <paramref name="maxWidth"/> wide, as a JPEG; null if it cannot be read.</summary>
    internal static byte[]? Shrink(byte[] image, int maxWidth)
    {
        try
        {
            using var input = new MemoryStream(image);
            using var source = System.Drawing.Image.FromStream(input);
            if (source.Width <= 0 || source.Height <= 0)
                return null;
            int width = Math.Min(maxWidth, source.Width);
            int height = Math.Max(1, (int)Math.Round(source.Height * (width / (double)source.Width)));
            using var small = new System.Drawing.Bitmap(width, height);
            using (var g = System.Drawing.Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(source, 0, 0, width, height);
            }
            var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var quality = new System.Drawing.Imaging.EncoderParameters(1);
            quality.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
            using var output = new MemoryStream();
            small.Save(output, codec, quality);
            return output.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            return null;   // GDI+ answers a bad image with any of these
        }
    }

    public void GoBack() { try { Core?.GoBack(); } catch { } }
    public void GoForward() { try { Core?.GoForward(); } catch { } }
    public void Reload() { try { Core?.Reload(); } catch { } }
    public void Stop() { try { Core?.Stop(); } catch { } }
    public void OpenDevTools() { try { Core?.OpenDevToolsWindow(); } catch { } }
    public void OpenTaskManager() { try { Core?.OpenTaskManagerWindow(); } catch { } }

    // --- ITabHandle (suspend and discard; nothing calls the suspend half on a timer any more) ---

    public async Task<bool> TrySuspendAsync()
    {
        var core = Core;
        if (State != TabState.Hidden || core is null || _webView is null || _webView.Visible)
            return false;
        // Not while something is reading it. Freezing a renderer underneath a running
        // evaluation is how a script that was about to settle never settles.
        if (IsBeingRead)
            return false;
        try
        {
            if (_lowMemoryApplied)
                SetLowMemoryTarget(false); // docs: don't mix manual Low with suspension
            Breadcrumbs.Note($"{Id} asking the engine to suspend it");
            bool suspended = await core.TrySuspendAsync();
            Breadcrumbs.Note($"{Id} suspend answered: {suspended}");
            if (suspended && IsBeingRead)
            {
                // Checked again: a read that arrived during the await would otherwise
                // have its renderer frozen underneath it, which is the intermittent
                // failure the counter exists to stop.
                try { core.Resume(); } catch { }
                return false;
            }
            if (suspended && State == TabState.Hidden) // state may have changed across the await
            {
                State = TabState.Suspended;
                RaiseUpdated();
            }
            return suspended;
        }
        catch
        {
            return false;
        }
    }

    public void Discard()
    {
        if (_webView is null)
            return;
        bool wasActive = State == TabState.Active;
        Breadcrumbs.Note($"{Id} discarded ({State})");
        DetachAndDisposeWebView();
        State = TabState.Discarded;
        RaiseUpdated();
        if (wasActive)
            _ = _owner.ReactivateAsync(this); // crash path: bring it straight back
    }

    public void SetLowMemoryTarget(bool low)
    {
        try
        {
            var core = Core;
            if (core is null)
                return;
            core.MemoryUsageTargetLevel = low
                ? CoreWebView2MemoryUsageTargetLevel.Low
                : CoreWebView2MemoryUsageTargetLevel.Normal;
            _lowMemoryApplied = low;
        }
        catch { }
    }

    // --- WebView2 event handlers ---

    private void OnDocumentTitleChanged(object? sender, object e)
    {
        var title = Core?.DocumentTitle;
        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title;
            RaiseUpdated();
        }
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        Url = Core?.Source ?? Url;
        _committedSource = Url;
        RaiseUpdated();
    }

    // A new document, not a same-document move (pushState, a #fragment): anything an agent's
    // script did to the last one is gone with it. See AgentScriptedThisDocument.
    private void OnContentLoading(object? sender, CoreWebView2ContentLoadingEventArgs e)
    {
        Interlocked.Exchange(ref _documentStarted, Interlocked.Increment(ref s_marks));
        if (_lastNavigationStarted is { History: false } started && started.Id == e.NavigationId)
            Volatile.Write(ref _historyAfterScript, 0);
    }

    private void OnHistoryChanged(object? sender, object e) => RaiseUpdated();

    private async void OnFaviconChanged(object? sender, object e)
    {
        try
        {
            var core = Core;
            if (core is null)
                return;
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || stream.Length == 0)
                return;
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            buffer.Position = 0;
            using var image = Image.FromStream(buffer);
            var copy = new Bitmap(image); // detach from the stream's lifetime
            Favicon?.Dispose();
            Favicon = copy;
            RaiseUpdated();
        }
        catch
        {
            // Favicons are cosmetic; never let them take a tab down.
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.IsUserInitiated || !e.IsRedirected)
            _recentErrors.Clear(); // fresh page, fresh slate for the error indicator
        // Redirects included: the same navigation, now heading somewhere else.
        NoteNavigationUnderWay(e.NavigationId, e.Uri);
        bool history;
        try { history = e.NavigationKind == CoreWebView2NavigationKind.BackOrForward; }
        catch (Exception ex) when (ex is NotImplementedException or System.Runtime.InteropServices.COMException)
        {
            history = true;   // a runtime that cannot say: taken as the case that is refused
        }
        _lastNavigationStarted = (e.NavigationId, history);
        if (history && Interlocked.Read(ref _agentScript) != 0)
            Volatile.Write(ref _historyAfterScript, 1);

        // Hand this navigation to whoever asked for this url. Redirects are skipped: the
        // engine keeps the same NavigationId across one, so re-stamping would be a no-op
        // anyway, and skipping stops a wait registered midway through a redirect chain
        // from claiming a navigation it did not ask for.
        if (!e.IsRedirected)
        {
            NoteNavigationStarted(e.NavigationId);
            StampLoadWaiters(e.NavigationId, e.Uri);
            // The typed site's own navigation is the first to start for its address; any
            // other navigation starting means the person has gone elsewhere.
            (_wwwRetry, _wwwRetryNavigation) = ClaimWwwRetry(_wwwRetry, _wwwRetryNavigation, _wwwRetryArmedAt, Environment.TickCount64, e.Uri, e.NavigationId);
        }
    }

    // A site typed into the address bar as a bare name, and the www. address to try when that
    // name does not exist (see ArmWwwRetry).
    private (string Url, string Alternative)? _wwwRetry;
    private ulong _wwwRetryNavigation;
    private long _wwwRetryArmedAt;

    /// <summary>How long an arming waits for its navigation to start: one that never starts (a tab that could not) is forgotten.</summary>
    internal const long WwwRetryArmedFor = 10_000;

    /// <summary>
    /// For an address the person typed as a bare name ("mixamo.com"): if that name turns out not
    /// to exist, go to www. of it instead, once. Other browsers do the same, and without it the
    /// person had to search for the site and click the result. Called just before navigating.
    /// </summary>
    internal void ArmWwwRetry(string url)
    {
        _wwwRetry = UrlHeuristics.WwwAlternative(url) is { } alternative ? (url, alternative) : null;
        _wwwRetryNavigation = 0;
        _wwwRetryArmedAt = Environment.TickCount64;
    }

    /// <summary>
    /// A navigation starting while a retry is armed: the first one to the typed address, within
    /// <see cref="WwwRetryArmedFor"/> of arming, claims it; any other start, or one too late,
    /// disarms it (the person or a page went elsewhere). A claimed retry stays with its navigation.
    /// </summary>
    internal static ((string Url, string Alternative)? Armed, ulong Navigation) ClaimWwwRetry(
        (string Url, string Alternative)? armed, ulong claimed, long armedAt, long now, string startUri, ulong startNavigation)
    {
        if (armed is not { } retry)
            return (null, 0);
        if (claimed != 0)
            return startNavigation == claimed ? (armed, claimed) : (null, 0);
        return now - armedAt <= WwwRetryArmedFor && SameAddress(startUri, retry.Url) ? (armed, startNavigation) : (null, 0);
    }

    internal static bool SameAddress(string a, string b)
        => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
           && x.Scheme == y.Scheme && string.Equals(x.IdnHost, y.IdnHost, StringComparison.OrdinalIgnoreCase)
           && x.Port == y.Port && x.PathAndQuery == y.PathAndQuery;   // a name with accents as the engine spells it

    /// <summary>
    /// Where to go instead when a navigation ends: the www. address, only for the typed site's
    /// own navigation and only when its name was not found. Null otherwise.
    /// </summary>
    internal static string? WwwRetryFor((string Url, string Alternative)? armed, ulong armedNavigation, ulong navigation, bool success, CoreWebView2WebErrorStatus status)
        => armed is { } retry && armedNavigation != 0 && navigation == armedNavigation && !success
           && status == CoreWebView2WebErrorStatus.HostNameNotResolved
            ? retry.Alternative
            : null;

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        bool retrying = false;
        if (WwwRetryFor(_wwwRetry, _wwwRetryNavigation, e.NavigationId, e.IsSuccess, e.WebErrorStatus) is { } www
            && _webView is { IsDisposed: false } view)
        {
            retrying = true;
            ulong failed = e.NavigationId;
            var core = Core;
            DebugLog.Write("Typed address not found; trying its www. address");
            // Navigating from inside NavigationCompleted invites re-entrancy: hop to the loop.
            // Only if nothing else has started since (the person pressing Enter on another
            // address, a page or an agent navigating) and the tab still has the same view.
            view.BeginInvoke(async () =>
            {
                if (_disposed || !ReferenceEquals(Core, core) || _lastNavigationStarted?.Id != failed)
                    return;
                // Not going after all: the error the first load held back is said after all.
                try
                {
                    if (!await NavigateAsync(www))
                    {
                        DebugLog.Write("www. retry did not go");
                        AddError($"Page failed to load: {CoreWebView2WebErrorStatus.HostNameNotResolved}");
                        RaiseUpdated();
                    }
                }
                catch (Exception ex)
                {
                    DebugLog.Write("www. retry failed: " + ex.GetType().Name);
                    AddError($"Page failed to load: {CoreWebView2WebErrorStatus.HostNameNotResolved}");
                    RaiseUpdated();
                }
            });
        }
        if (_wwwRetry is not null && e.NavigationId == _wwwRetryNavigation)
            (_wwwRetry, _wwwRetryNavigation) = (null, 0);   // that navigation is over, retried or not: once only
        if (e.IsSuccess)
        {
            PageLoaded?.Invoke(this, EventArgs.Empty);
        }
        else if (IsFinishedOAuthCallback(Url, e.WebErrorStatus))
        {
            ShowSignInComplete();
        }
        else if (!retrying && e.WebErrorStatus is not (CoreWebView2WebErrorStatus.OperationCanceled
                 or CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired))
        {
            AddError($"Page failed to load: {e.WebErrorStatus}");
        }
        // Whatever the outcome, this navigation is over: anyone who was waiting for this
        // one gets the answer rather than the full timeout, and gets to know which answer
        // it was. Anyone waiting for a different navigation is left waiting for it.
        ReleaseLoadWaiters(e.NavigationId, e.IsSuccess);
        NoteNavigationFinished(e.NavigationId, e.IsSuccess);
        NoteNavigationOver(e.NavigationId);
        RaiseUpdated();
    }

    /// <summary>
    /// A sign-in that already succeeded, not a failure. Tools like "gh auth login" run a
    /// one-shot listener on a loopback port, take the code the provider redirects back
    /// with, and shut down immediately. The browser's follow-up request then finds
    /// nothing, which surfaces as ConnectionReset on a blank page and reads like the
    /// login broke when it did not.
    /// </summary>
    internal static bool IsFinishedOAuthCallback(string url, CoreWebView2WebErrorStatus status)
    {
        if (status is not (CoreWebView2WebErrorStatus.ConnectionReset
            or CoreWebView2WebErrorStatus.ConnectionAborted
            or CoreWebView2WebErrorStatus.CannotConnect
            or CoreWebView2WebErrorStatus.ServerUnreachable))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            return false;
        return HasAuthorizationResult(uri.Query);
    }

    /// <summary>
    /// True only for a query carrying an actual authorization result: an exact "code" or
    /// "access_token" parameter with a value, and no "error".
    ///
    /// Substring matching was wrong and dangerous. A denial redirect carries
    /// "error=access_denied&amp;error_code=200051", and "error_code=" contains "code=", so a
    /// refused sign-in rendered as "Sign-in complete" and hid the real failure.
    /// </summary>
    internal static bool HasAuthorizationResult(string query)
    {
        bool found = false;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string key = Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
            string value = equals < 0 ? "" : pair[(equals + 1)..];

            // An explicit error wins outright, wherever it appears in the query.
            if (key.Equals("error", StringComparison.OrdinalIgnoreCase))
                return false;
            if (value.Length > 0
                && (key.Equals("code", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("access_token", StringComparison.OrdinalIgnoreCase)))
                found = true;
        }
        return found;
    }

    private const string SignInCompleteHtml = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>Sign-in complete</title>
        <style>
          html,body{margin:0;height:100%;background:#0a0406;color:#f8eced;
            font:400 16px/1.6 "Segoe UI",system-ui,sans-serif}
          body{display:grid;place-items:center;text-align:center}
          .card{max-width:30rem;padding:2rem}
          .tick{width:64px;height:64px;border-radius:50%;background:#fa3d4d;margin:0 auto 1.5rem;
            display:grid;place-items:center;font-size:32px;color:#fff}
          h1{font-size:1.5rem;margin:0 0 .5rem;font-weight:600}
          p{margin:0;color:#ac8c94}
        </style></head>
        <body><div class="card">
          <div class="tick">&#10003;</div>
          <h1>Sign-in complete</h1>
          <p>The app that asked for this has your authorization. You can close this tab.</p>
        </div></body></html>
        """;

    private void ShowSignInComplete()
    {
        // Navigating from inside NavigationCompleted is asking for re-entrancy, so hop
        // to the message loop first.
        _webView?.BeginInvoke(() =>
        {
            try { Core?.NavigateToString(SignInCompleteHtml); }
            catch { /* The tab is going away; a nicer page is not worth a crash. */ }
        });
    }

    /// <summary>
    /// A request from one of the browser's own pages (History, Downloads, Bookmarks, the new
    /// tab page), with which page asked. Raised only for those files, by exact path, so a
    /// site posting the same message is ignored: see <see cref="InternalPages"/>.
    /// </summary>
    public event EventHandler<(InternalPages.Page Page, string Json)>? PageRequest;

    /// <summary>The tab whose page opened this one as a new window, or null.</summary>
    internal Tab? Opener { get; set; }

    /// <summary>
    /// Whether a tab that just started a download exists only for it: opened by a page as a
    /// new window, and never shown a page of its own. That is what a download link with
    /// target=_blank makes, and it stayed behind as an empty tab. A new window that showed
    /// a page first, a download page that starts the file after a moment, is kept. So is one
    /// its opener wrote a report or a print view into: that stays at about:blank too, but
    /// with a title of its own.
    /// </summary>
    internal static bool OnlyOpenedForADownload(bool openedByAPage, string url, string title)
        => openedByAPage && url == "about:blank" && title is "" or "New tab" or "about:blank";

    /// <summary>
    /// Posts json to the browser's own page in this tab, but only when the document the
    /// tab is actually showing is that page. Not what Url says: Url moves to a new address
    /// the moment a navigation starts, so a reply or a downloads push could otherwise land
    /// in the site that tab was leaving, or stay with it for good when the site keeps the
    /// person with a "leave this page?" prompt.
    /// </summary>
    public void PostToPage(string json, InternalPages.Page expected)
    {
        if (ShownPage != expected)
            return;
        try { Core?.PostWebMessageAsJson(json); }
        catch { }
    }

    /// <summary>
    /// The address of the document this tab has committed to showing, or Url when it has
    /// no view. What the lock and the page routing go by, rather than an address still loading.
    /// </summary>
    internal string CommittedUrl
    {
        get
        {
            try { return Core?.Source ?? Url; }
            catch { return Url; }
        }
    }

    /// <summary>Which of the browser's own pages this tab is showing, or null.</summary>
    internal InternalPages.Page? ShownPage => InternalPages.Identify(CommittedUrl);

    // The committed address, kept in a plain field so the agent server can read it from its
    // own threads, where Core must not be touched. Url alone is not enough there: it moves
    // to a new address when a navigation starts and stays there if it never commits, with
    // the old page, one of the browser's own perhaps, still on screen.
    private volatile string _committedSource = "about:blank";

    /// <summary>The committed address, for other threads. See <see cref="ShownPage"/> on the UI thread.</summary>
    internal string CommittedSourceForOtherThreads => _committedSource;

    // The main-frame navigation the engine has announced and not yet finished. The engine
    // cannot commit a navigation before this thread has handled its NavigationStarting, but
    // it can commit one before this thread has handled the SourceChanged after it, so for a
    // moment the document on screen is newer than CommittedUrl. A Back click to one of the
    // browser's own pages is like that and never moves Url either. UI thread only.
    private (ulong Id, string Uri)? _navigationUnderWay;

    internal void NoteNavigationUnderWay(ulong navigationId, string uri) => _navigationUnderWay = (navigationId, uri);

    internal void NoteNavigationOver(ulong navigationId)
    {
        if (_navigationUnderWay?.Id == navigationId)
            _navigationUnderWay = null;
    }

    /// <summary>
    /// Throws when one of the browser's own pages is on screen, or on its way: by the address
    /// the host sent the tab to, or by a navigation the engine has started. Called by the
    /// agent API's script and capture paths at the moment they would run, after the wait for
    /// the page, which is long enough for the tab to arrive at one of those pages. A tab on
    /// its way from one of them to anywhere else is "leaving", which the agent server answers
    /// as not ready rather than forbidden.
    /// </summary>
    internal void RefuseOwnPage()
    {
        if (RefusalFor(Url, _navigationUnderWay?.Uri, CommittedUrl) is { } refused)
            throw refused;
    }

    /// <summary>
    /// The refusal for agent code or a capture, or null when it may go ahead. The decision
    /// <see cref="RefuseOwnPage"/> makes, apart from the tab, so each address can be tested:
    /// with no view the committed page is Url, and no test could tell the two apart.
    /// </summary>
    /// <param name="url">Where the host last sent the tab.</param>
    /// <param name="underWay">Where a navigation the engine has announced is heading, if one is.</param>
    /// <param name="committed">The document on screen.</param>
    internal static InternalPages.OwnPageRefusedException? RefusalFor(string url, string? underWay, string committed)
    {
        bool heading = InternalPages.Identify(url) is not null || InternalPages.Identify(underWay) is not null;
        if (!heading && InternalPages.Identify(committed) is null)
            return null;
        return new InternalPages.OwnPageRefusedException(leaving: !heading);
    }

    /// <summary>
    /// An account entry was clicked on Google's sign-in page in this tab: the page's address
    /// (which says the site it is for) and the account. Whether it was the person is the
    /// window's to decide.
    /// </summary>
    internal event EventHandler<(string Url, string Email)>? GoogleAccountChosen;

    /// <summary>
    /// A code was applied at a checkout on this tab's page (<see cref="Shopping.Checkout.WatchScript"/>),
    /// cleaned: the page's address and the code. Any page can post this, so it is the window's
    /// to decide whether to keep it (the person's own tab, the price check on).
    /// </summary>
    internal event EventHandler<(string Url, string Code)>? CodeApplied;

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // Our own pages post objects; everything else here is a string.
            if (InternalPages.Identify(e.Source) is { } page)
            {
                string json = e.WebMessageAsJson;
                if (json.StartsWith('{'))
                {
                    PageRequest?.Invoke(this, (page, json));
                    return;
                }
            }
            var message = e.TryGetWebMessageAsString();
            if (message is null)
                return;
            if (message.StartsWith("GERGUR_ERR:", StringComparison.Ordinal))
                AddError(message["GERGUR_ERR:".Length..]);
            else if (message.StartsWith("GERGUR_RES:", StringComparison.Ordinal))
                AddResourceFailure(message["GERGUR_RES:".Length..]);
            else if (message.StartsWith("GERGUR_EVAL:", StringComparison.Ordinal))
                CompleteAwaitedScript(message["GERGUR_EVAL:".Length..]);
            // Only from Google's own sign-in page: any page can post this text.
            else if (GoogleSignIn.ChoiceFrom(message, e.Source) is { } email)
                GoogleAccountChosen?.Invoke(this, (e.Source, email));
            else if (Shopping.Checkout.CodeFrom(message) is { } code)
                CodeApplied?.Invoke(this, (e.Source, code));
        }
        catch
        {
            // Non-string web messages from the page: ignore.
        }
    }

    /// <summary>
    /// A subresource failed to load. Requests our own blocklist killed are not page
    /// defects, and counting them would light up the indicator on every ad-heavy site
    /// purely because blocking works, so those are dropped. Anything else is a real
    /// broken asset and worth naming.
    /// </summary>
    private void AddResourceFailure(string payload)
    {
        int split = payload.IndexOf(' ');
        if (split <= 0)
            return;
        string tag = payload[..split];
        string url = payload[(split + 1)..];
        if (_owner.Blocker.IsBlockedUrl(url))
            return;
        AddError($"Failed to load {tag}: {url}");
    }

    private void AddError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        if (_recentErrors.Count > 0 && _recentErrors[^1] == message)
            return; // collapse immediate repeats
        _recentErrors.Add(message);
        if (_recentErrors.Count > 20)
            _recentErrors.RemoveAt(0);
        RaiseUpdated();
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        DebugLog.Write($"NewWindowRequested from={Url} target={e.Uri}");
        Breadcrumbs.Note($"{Id} page opened a new window");
        var deferral = e.GetDeferral();
        try
        {
            e.Handled = true;
            var tab = await _owner.CreatePopupTabAsync(opener: this);
            if (tab?.Core is not null)
                e.NewWindow = tab.Core; // the opener drives navigation; preserves window.open semantics
            else
            {
                e.Handled = false;
                // The engine opens a window of its own, which nothing of ours watches: a
                // download in it shows the engine's flyout. Written so that can be told apart.
                DebugLog.WriteAlways($"a new window was left to the engine ({Id}): no view for it");
            }
        }
        catch (Exception ex)
        {
            e.Handled = false;
            DebugLog.WriteAlways($"a new window was left to the engine ({Id}): {ex.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        DebugLog.Write($"ProcessFailed url={Url} kind={e.ProcessFailedKind}");
        // Always recorded, and without an address: what the engine says went wrong, which
        // is the one thing a hung or dead tab leaves to be found afterwards.
        DebugLog.WriteAlways($"engine process failed ({Id}): {e.ProcessFailedKind}, {e.Reason}, exit {e.ExitCode}");
        Breadcrumbs.Note($"{Id} engine process failed: {e.ProcessFailedKind}");
        // GPU/utility failures recover on their own; only a dead/hung renderer needs us.
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited)
        {
            // Not from inside the callback: this disposes the very view that is calling
            // back, and the engine's callbacks are not written for that. And only if it is
            // still that view by then, so a tab already rebuilt is not discarded again.
            var failing = sender as CoreWebView2;
            AfterCallback(() =>
            {
                if (_webView is not null && ReferenceEquals(Core, failing))
                    Discard();
            });
        }
        else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
            && sender is CoreWebView2 hung)
        {
            // Not discarded at once. A heavy page on a busy machine may go unresponsive for a
            // while and then carry on (suspected for Gmail while a game engine compiles, not
            // reproduced), and throwing it away on the first report would kill it just as it
            // was about to finish loading.
            AfterCallback(() => _ = DiscardIfStillHungAsync(hung));
        }
        else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            Breadcrumbs.Note($"{Id} an unresponsive report arrived with no view to wait on");
        }
    }

    /// <summary>How long an unresponsive page is left alone before it is asked whether it is there.</summary>
    internal static readonly TimeSpan HungGrace = TimeSpan.FromSeconds(20);

    /// <summary>How long it has to answer that question.</summary>
    internal static readonly TimeSpan HungProbe = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A page the engine reported as not responding, raised with true when it is being waited
    /// on, and with false when that ends with the page back. Said out loud, because 40 seconds
    /// of a frozen page with nothing on screen reads as the browser being broken.
    /// </summary>
    public event EventHandler<bool>? NotRespondingChanged;

    // The view being waited on. Per view, not per tab: a view rebuilt during the wait and then
    // hung again is a different page and needs its own.
    private CoreWebView2? _watchedHung;

    /// <summary>Whether this tab is being waited on as not responding, for a window that takes it over.</summary>
    internal bool IsWaitingOnPage => _watchedHung is not null;

    /// <summary>
    /// A page that did not come back and is about to be discarded, so the person can be told it
    /// was reloaded: that loses what was typed into it, and doing it silently reads as a glitch.
    /// </summary>
    public event EventHandler? DiscardedAfterHang;

    internal enum HungVerdict { Gone, Recovered, Hung }

    /// <summary>
    /// What to make of a page that was reported as not responding: wait, check it is still the
    /// view that was reported, ask it something, and check again. Apart from the engine, so
    /// each outcome can be tested. A probe that cannot be issued or fails counts as no answer.
    /// </summary>
    internal static async Task<HungVerdict> JudgeHungPageAsync(
        Func<Task> grace, Func<bool> stillTheSameView, Func<Task<bool>> probe)
    {
        await grace();
        if (!stillTheSameView())
            return HungVerdict.Gone;   // closed, discarded or rebuilt meanwhile
        bool answered;
        try { answered = await probe(); }
        catch { answered = false; }
        if (!stillTheSameView())
            return HungVerdict.Gone;
        return answered ? HungVerdict.Recovered : HungVerdict.Hung;
    }

    private async Task DiscardIfStillHungAsync(CoreWebView2 hung)
    {
        if (ReferenceEquals(_watchedHung, hung))
        {
            Breadcrumbs.Note($"{Id} second report for a page already being waited on");
            return;
        }
        // Queued behind the callback, so the view may be gone by now: nothing to wait on or to say.
        if (_disposed || _webView is null || !ReferenceEquals(Core, hung))
        {
            Breadcrumbs.Note($"{Id} not-responding report for a view that is already gone");
            return;
        }
        _watchedHung = hung;
        bool said = false;
        try
        {
            Breadcrumbs.Note($"{Id} page not responding, waiting {HungGrace.TotalSeconds:0}s before asking it");
            said = true;
            NotRespondingChanged?.Invoke(this, true);
            var verdict = await JudgeHungPageAsync(
                () => Task.Delay(HungGrace),
                () => !_disposed && _webView is not null && ReferenceEquals(Core, hung),
                // Not asked of a view that is asleep: that would wake it. It counts as no answer, so
                // a sleeping view the engine reports as unresponsive is discarded after the wait,
                // as it was at once before: intended.
                async () => State != TabState.Suspended
                    && (await WithBudget(hung.ExecuteScriptAsync("1"), HungProbe, "")).InTime);
            if (verdict != HungVerdict.Hung)
            {
                Breadcrumbs.Note($"{Id} page {(verdict == HungVerdict.Recovered ? "answered after all" : "is gone")}; kept");
                return;
            }
            DebugLog.WriteAlways($"a page ({Id}) did not answer for {(HungGrace + HungProbe).TotalSeconds:0}s and was discarded");
            Breadcrumbs.Note($"{Id} page still not answering, discarding it");
            DiscardedAfterHang?.Invoke(this, EventArgs.Empty);
            Discard();
        }
        catch (Exception ex)
        {
            DebugLog.WriteAlways($"a page that stopped responding could not be checked ({Id}): {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_watchedHung, hung))
                _watchedHung = null;
            // Whatever became of the tab: the message is the window's to take down, and it only
            // takes down its own words.
            if (said)
                NotRespondingChanged?.Invoke(this, false);
        }
    }
    /// <summary>
    /// Runs something once the engine callback that asked for it has returned. A view must
    /// not be disposed, nor its tab closed, from inside one of its own events: a page that
    /// closes itself (a sign-in popup, once the account is chosen) and a renderer that dies
    /// both arrive that way, and the window froze around them.
    /// </summary>
    private void AfterCallback(Action action)
    {
        var host = _owner.Host;
        if (host.IsDisposed || !host.IsHandleCreated)
        {
            // The window is gone, and the tab with it. Said, so that a dead view left
            // standing by a window that has no handle yet is not a silent one.
            Breadcrumbs.Note($"{Id} an engine callback arrived with no window to act in");
            return;
        }
        host.BeginInvoke(action);
    }

    private void OnWebViewKeyDown(object? sender, KeyEventArgs e) => WebViewKeyDown?.Invoke(this, e);

    private void RaiseUpdated() => Updated?.Invoke(this, EventArgs.Empty);

    private void DetachAndDisposeWebView()
    {
        _playsBehind = false;
        // The one place every way of losing the view for good goes through: discarded to
        // save memory, closed, or a renderer that died. Nothing is going to load or reply
        // now, so say so rather than leaving every caller to sit out its full timeout,
        // which for an evaluation is up to two minutes of a request thread going nowhere.
        AbandonLoadWaiters();
        AbandonPendingLoad();
        AbandonAwaitedScripts("the tab went to sleep while the script was running");
        DropView();
    }

    /// <summary>
    /// Takes the view away without answering anyone waiting on the tab.
    ///
    /// For clearing up after a build that failed, where somebody is about to try again and
    /// still wants their answer. Tearing the whole thing down there told a /navigate?wait
    /// caller its page had not loaded, the rebuild then succeeded, the page arrived, and
    /// the endpoint reported loaded:false for a page sitting right there: the wrong answer
    /// that looks fine, which is the shape this file works hardest to avoid.
    /// </summary>
    private void DropView()
    {
        var webView = _webView;
        _webView = null;
        _watchedHung = null;   // an engine wrapper is not kept past its view
        _committedSource = Url;   // no document now; the address is what a rebuild shows
        _navigationUnderWay = null;
        _ensureLiveTask = null;
        _lowMemoryApplied = false;
        // Belongs to the engine going away; holding it kept that engine's wrapper alive
        // until the next build.
        _pageCleanupScript = null;
        // Its event receivers belong to the engine going away too, and so do its frames.
        Interlocked.Exchange(ref _fedCm, null)?.Dispose();
        _frames.Clear();

        // The pixels went with the view. Leaving this latched meant a tab discarded after
        // fifteen minutes still claimed to have something to photograph, so a screenshot
        // built a fresh hidden view and captured it before the page had loaded: a blank
        // png at 200, and an engine process started to produce it.
        HasRendered = false;

        if (webView is null)
            return;
        try
        {
            webView.KeyDown -= OnWebViewKeyDown;
            _owner.Host.Controls.Remove(webView);
            webView.Dispose(); // takes CoreWebView2 (and our handlers on it) down with it
        }
        catch { }
    }

    /// <summary>Whether the tab has been closed, for any thread: a sign-in popup closes itself once it is done.</summary>
    internal bool Closed => Volatile.Read(ref _disposed);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Opener = null;   // a closed popup lets go of its opener; TabManager clears the other direction
        DetachAndDisposeWebView();
        State = TabState.Discarded;
        Favicon?.Dispose();
        Favicon = null;
    }
}
