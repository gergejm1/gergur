using Gergur.Blocking;
using Gergur.Data;
using Gergur.Tabs;
using Gergur.UI;
using Microsoft.Web.WebView2.Core;

namespace Gergur.App;

/// <summary>
/// Everything the windows share. One <see cref="BrowserEnvironment"/> above all:
/// every tab in every window then lives in a single browser process group, which is
/// the whole point of the memory policy. Also one blocklist, one history and bookmark
/// store, one tunnel, one agent server. Windows come and go around it.
/// </summary>
public sealed class AppSession
{
    private readonly List<MainForm> _windows = new();

    // The list belongs to the UI thread. WindowInUse is asked from the agent server's
    // request threads and the pipe thread a second launch forwards links on, where copying
    // the list while a window opens or closes throws or copies a torn list, so it copies
    // under this lock. Not every reader takes it: AgentServer.AllTabs reads unlocked and
    // retries, and most other reads happen on the UI thread inside OnUiAsync.
    private readonly object _windowsLock = new();

    public Settings Settings { get; }

    /// <summary>The settings this engine was started with: what a change to a restart setting is measured against.</summary>
    public Settings StartedWith { get; }
    public BrowserEnvironment Env { get; }
    public RequestBlocker Blocker { get; }
    public HistoryStore History { get; } = new();

    /// <summary>What agents have done since the browser started, for the agents panel.</summary>
    public AgentActivity Agents { get; } = new();

    /// <summary>Questions agents are waiting on the person for, shown in a bar across their windows.</summary>
    public AgentAsks Asks { get; } = new();
    /// <summary>The person's own price tracker on this computer, for the price check (see "Price check" in CLAUDE.md).</summary>
    public Shopping.GlitchDeals Deals { get; } = Shopping.GlitchDeals.ForThisInstance();

    /// <summary>Every profile's bookmarks, each its own list (see "Profiles" in CLAUDE.md).</summary>
    public ProfileBookmarks Bookmarks { get; } = new();

    /// <summary>The Google account the person signs in to each site with, learned from their own sign-ins.</summary>
    public GoogleAccountStore GoogleAccounts { get; } = new();

    /// <summary>The profiles a tab can be in besides the default one (see "Profiles" in CLAUDE.md).</summary>
    public ProfileStore Profiles { get; }
    public DownloadManager Downloads { get; } = new();

    /// <summary>Which tab the toolbar's now-playing control drives, across the person's windows.</summary>
    internal NowPlaying Media { get; } = new();

    /// <summary>The song recognizer's library, read the first time it is needed.</summary>
    private readonly Lazy<Music.SongLibrary> _songLibrary = new(() => new Music.SongLibrary());

    /// <summary>The song recognizer: learns the person's songs, and says what a tab plays (<see cref="Music.SongListener"/>).</summary>
    internal Music.SongListener Songs => _songs ??= new Music.SongListener(() => _songLibrary.Value, () => Settings.LearnSongs, service: SongService);

    /// <summary>Shazam through SongRec, while the setting is on and SongRec is installed.</summary>
    internal Music.Shazam SongService => _songService ??= new(() => Settings.ShazamSongs);

    /// <summary>The songs "What song is this?" named, kept in the data folder (<see cref="Music.SongHistory"/>).</summary>
    internal Music.SongHistory SongHistory => _songHistory ??= new(Path.Combine(Settings.DataDir, "songs", "heard.json"));
    private Music.SongHistory? _songHistory;
    private Music.Shazam? _songService;

    /// <summary>
    /// Whether the song library is filled from the internet now: not while Shazam answers, since
    /// the library is then only its stand-in (hours of downloads for nothing).
    /// </summary>
    internal bool FillingSongLibrary => Settings.BuildSongLibrary && !SongService.Ready;
    private Music.SongListener? _songs;
    public DropStore Drop { get; } = new();

    /// <summary>When the phone panel was last opened in any window: what came from the phone after it is new, and dots the phone button.</summary>
    public DateTime DropSeenUtc { get; set; } = DateTime.UtcNow;
    public DropServer? PhoneBridge { get; private set; }
    public VpnTunnel Vpn { get; }
    public AgentServer? Agent { get; private set; }

    /// <summary>Windows in creation order; the first is the one restored at startup.</summary>
    public IReadOnlyList<MainForm> Windows => _windows;

    /// <summary>
    /// The window the person last brought to the front. Kept here because the agent API
    /// needs it from its own threads, and asking a form whether it has focus from anywhere
    /// but the UI thread always says no: GetFocus only sees the calling thread's queue. So
    /// "the focused window" silently meant "the first window", and a request naming no tab
    /// navigated or typed into window 0's page while the person was working in another.
    /// </summary>
    public MainForm? LastActiveWindow { get; private set; }

    /// <summary>
    /// The person's own window they were in last, never an agent's: where the screen goes
    /// back to when they hide an agent's window they brought forward. LastActiveWindow will
    /// not do, because bringing the agent's window forward made it that.
    /// </summary>
    public MainForm? LastPersonsWindow { get; private set; }

    public void NoteActive(MainForm window)
    {
        LastActiveWindow = window;
        if (!window.OpenedByAgent)
            LastPersonsWindow = window;
    }

    /// <summary>
    /// Which window to put in front when an agent's window is hidden again: the person's one
    /// used last if it can take the front, otherwise the first that can, otherwise none (the
    /// agent's window still goes to the back). Apart from any window, so a test can pin it.
    /// </summary>
    internal static T? WindowToReturnTo<T>(IReadOnlyList<T> windows, T? lastPersons, T leaving, Func<T, bool> canTakeTheFront) where T : class
        => lastPersons is not null && !ReferenceEquals(lastPersons, leaving) && windows.Contains(lastPersons) && canTakeTheFront(lastPersons)
            ? lastPersons
            : windows.FirstOrDefault(w => !ReferenceEquals(w, leaving) && canTakeTheFront(w));

    /// <summary>
    /// The window a request that names none means: the one last brought to the front, or
    /// the first when that one has gone or nothing has been brought forward yet. Also
    /// where a link opened from another app lands, which had the same always-window-0 bug.
    /// </summary>
    public MainForm? WindowInUse()
    {
        MainForm[] windows;
        lock (_windowsLock)
            windows = _windows.ToArray();
        return PickWindow(windows, LastActiveWindow);
    }

    /// <summary>
    /// Where a link from another app opens: the person's own window used last, so having
    /// just looked at an agent's window does not send their link into it (and make it
    /// theirs). The window in use when none of theirs is left.
    /// </summary>
    public MainForm? WindowForPersonsLink()
    {
        MainForm[] windows;
        lock (_windowsLock)
            windows = _windows.ToArray();
        return PickPersonsWindow(windows, LastPersonsWindow, LastActiveWindow, w => !w.OpenedByAgent);
    }

    /// <summary>
    /// The choice for <see cref="WindowForPersonsLink"/>, apart from any window, so a test can
    /// pin it: their last window, else any of theirs, else the window in use.
    /// </summary>
    internal static T? PickPersonsWindow<T>(IReadOnlyList<T> windows, T? lastPersons, T? lastActive, Func<T, bool> isTheirs) where T : class
        => lastPersons is not null && windows.Contains(lastPersons) ? lastPersons
            : windows.FirstOrDefault(isTheirs) ?? PickWindow(windows, lastActive);

    /// <summary>The choice itself, apart from any window, so a test can pin it.</summary>
    internal static T? PickWindow<T>(IReadOnlyList<T> windows, T? last) where T : class
        => last is not null && windows.Contains(last) ? last : windows.FirstOrDefault();

    /// <summary>
    /// The one live session. How a url forwarded from a second launch finds a window
    /// to open in, without the entry point having to hold a form reference that a
    /// tear-off could outlive.
    /// </summary>
    public static AppSession? Current { get; private set; }

    private AppSession(Settings settings, BrowserEnvironment env, RequestBlocker blocker, VpnTunnel vpn, ProfileStore profiles)
    {
        Settings = settings;
        Profiles = profiles;
        StartedWith = settings.Clone();
        Env = env;
        Blocker = blocker;
        Vpn = vpn;
    }

    /// <summary>The tunnel must already be listening: the engine reads its proxy flag at startup.</summary>
    public static async Task<AppSession> CreateAsync(Settings settings, VpnTunnel vpn)
    {
        var blocker = new RequestBlocker(settings.BlocklistEnabled) { Relaxed = RelaxedSites.Parse(settings.RelaxedSites) };
        // A downloaded uBlock Origin Lite update takes over here, while no engine has its files open.
        if (settings.UBlockLite)
            Blocking.UBlockLite.PromotePending();
        // A deleted profile's data goes here too, the one time nothing has it open.
        var profiles = new ProfileStore();
        profiles.RemoveDeletedData(BrowserEnvironment.UserDataFolder, Settings.DataDir);
        var env = await BrowserEnvironment.CreateAsync(settings);
        return Current = new AppSession(settings, env, blocker, vpn, profiles);
    }

    private CancellationTokenSource? _songCatalogStop;
    private Task? _songCatalogRun;

    /// <summary>
    /// Fills the song library for the life of the app (<see cref="Music.SongCatalog"/>), off the
    /// UI thread, from a couple of minutes after start so it never competes with the session
    /// coming back. It reads <see cref="Settings.BuildSongLibrary"/> as it goes, so turning it
    /// on or off needs no restart.
    /// </summary>
    public void StartSongCatalog()
    {
        if (_songCatalogStop is not null)
            return;
        _songCatalogStop = new CancellationTokenSource();
        var stop = _songCatalogStop.Token;
        _songCatalogRun = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                using var web = new Music.CatalogWeb();
                var catalog = new Music.SongCatalog(_songLibrary.Value, () => FillingSongLibrary, web, Music.PreviewAudio.Decode,
                    progressPath: Path.Combine(Music.SongLibrary.DefaultFolder, "catalog.json"));
                await catalog.RunAsync(TimeSpan.Zero, stop);
            }
            catch (Exception ex)
            {
                // Only the catalog's own: nobody is waiting on this task but the wait at closing.
                Gergur.Diagnostics.DebugLog.WriteAlways($"the song catalog could not start: {ex.Message}");
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Ends the catalog as the app closes, so the songs it holds are written. Waits a moment for
    /// that and no more: anything lost is only fetched again.
    /// </summary>
    public void StopSongCatalog()
    {
        _songCatalogStop?.Cancel();
        _songCatalogRun?.Wait(TimeSpan.FromSeconds(2));
    }

    private CancellationTokenSource? _uBlockStop;

    /// <summary>
    /// Keeps uBlock Origin Lite current for the life of the app (Blocking/UBlockLite.cs). UI
    /// thread; the checks run off it and hand back through <paramref name="onUi"/>: a first
    /// download is loaded into the profile at once, and what happened is said in the status
    /// line of the window in use.
    /// </summary>
    public void StartUBlockLite(Action<Action> onUi)
    {
        if (!Settings.UBlockLite || _uBlockStop is not null)
            return;
        _uBlockStop = new CancellationTokenSource();
        var stop = _uBlockStop.Token;
        UBlockLite.Updated += text => onUi(() => WindowInUse()?.ShowStatus(text));
        UBlockLite.LoadedLate += () => onUi(HandOver);
        // Soon when there is none yet, so a first run is not long without it.
        var first = UBlockLite.VersionIn(UBlockLite.CurrentFolder) is null ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1);
        _ = Task.Run(() => UBlockLite.KeepCurrentAsync(() => onUi(LoadUBlockNow), first, stop));
    }

    /// <summary>
    /// UI thread: loads a first download into each browser profile through one live tab of
    /// it. A profile with none (every tab of it asleep) loads it with the next view built in
    /// it (UBlockLite.EnsureLoadedOnceAsync).
    /// </summary>
    private void LoadUBlockNow()
    {
        MainForm[] windows;
        lock (_windowsLock)
            windows = _windows.ToArray();
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var window in windows)
        {
            if (window.IsDisposed || window.Tabs is not { } tabs)
                continue;
            foreach (var tab in tabs.Tabs)
            {
                if (done.Contains(tab.Profile))
                    continue;
                CoreWebView2Profile? profile = null;
                try { profile = tab.Core?.Profile; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                if (profile is not null)
                {
                    done.Add(tab.Profile);
                    _ = LoadThenHandOverAsync(profile);
                }
            }
        }
    }

    /// <summary>
    /// Loads it, then hands YouTube over to it in the tabs already open: their page cleanup
    /// script was registered before it ran, with Gergur's own YouTube code switched on, and
    /// from their next page it is the version that leaves YouTube alone. UI thread.
    /// </summary>
    private async Task LoadThenHandOverAsync(CoreWebView2Profile profile)
    {
        await UBlockLite.LoadNowAsync(profile, Settings);
        if (UBlockLite.IsLoadedIn(profile.ProfileName))
            HandOver();
    }

    /// <summary>UI thread: YouTube handed over in the tabs already open, and the person told it runs.</summary>
    private void HandOver()
    {
        MainForm.ApplyLiveSettings(this);
        WindowInUse()?.ShowStatus($"uBlock Origin Lite {UBlockLite.LoadedVersion} is running; pages loaded from now on use it.");
    }

    /// <summary>One server for the whole app; it reaches every window's tabs.</summary>
    public void StartAgent()
    {
        if (Agent is not null || !Settings.AgentServerEnabled)
            return;
        try
        {
            Agent = new AgentServer(this, Settings.AgentServerPort);
            Agent.Start();
        }
        catch (Exception ex)
        {
            // Browsing works without it, but say why: a silent failure leaves an MCP
            // client reporting "connection refused" with nothing to diagnose.
            Agent = null;
            Diagnostics.DebugLog.WriteAlways($"agent server did not start: {ex.Message}");
        }
    }

    /// <summary>
    /// Why the bridge is not running, or null when it is. Kept so the window can say what
    /// went wrong: "Phone drop is not running" on its own sends you looking through
    /// settings for a problem that is one port already in use.
    /// </summary>
    public string? PhoneBridgeError { get; private set; }

    /// <summary>
    /// Brings up the phone bridge when it is switched on. Separate from StartAgent
    /// because this one listens beyond loopback: it stays off unless asked for.
    /// </summary>
    public void StartPhoneBridge()
    {
        if (PhoneBridge is not null || !Settings.DropEnabled)
            return;
        try
        {
            PhoneBridge = new DropServer(Drop, Settings);
            PhoneBridge.Start();
            PhoneBridgeError = null;
        }
        catch (Exception ex)
        {
            PhoneBridge = null;
            PhoneBridgeError = BridgeErrorFor(ex, Settings.DropPort);
            Diagnostics.DebugLog.WriteAlways($"phone bridge did not start: {ex.Message}");
        }
    }

    /// <summary>
    /// What to tell the user when the bridge did not come up. Only an actual conflict is
    /// worth sending them to the port setting: access denied and address not available
    /// are SocketExceptions too, and changing a port that is not the problem wastes an
    /// evening. Everything else says what happened and what it means here.
    /// </summary>
    internal static string BridgeErrorFor(Exception ex, int port) => ex switch
    {
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
            => $"Port {port} is already in use. Change it in Settings.",
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AccessDenied }
            => $"Windows would not let Gergur listen on port {port}. Something may have "
             + "reserved it, or a policy blocks it. Try a different port in Settings.",
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressNotAvailable }
            => "This PC has no network address to listen on. Connect to Wi-Fi and turn the phone drop on again.",
        _ => ex.Message,
    };

    public void StopPhoneBridge()
    {
        PhoneBridge?.Stop();
        PhoneBridge = null;
        // Cleared with it: otherwise turning the drop off leaves the last failure on
        // record, and the window reports a port conflict that no longer exists.
        PhoneBridgeError = null;
    }

    public void AddWindow(MainForm window)
    {
        lock (_windowsLock)
            _windows.Add(window);
    }

    /// <summary>Drops a closed window and, when it was the last one, tears the shared services down.</summary>
    public void RemoveWindow(MainForm window)
    {
        lock (_windowsLock)
            _windows.Remove(window);
        if (LastActiveWindow == window)
            LastActiveWindow = null;
        if (LastPersonsWindow == window)
            LastPersonsWindow = null;
        if (_windows.Count > 0)
            return;
        Agent?.Stop();
        Agent = null;
        StopPhoneBridge();
        Vpn.Stop();
    }

    private QuitGate? _quitGate;
    private QuitGate Gate => _quitGate ??= new QuitGate(WriteSession);

    /// <summary>
    /// Whether the whole app is quitting (a restart, Windows shutting down, --quit), as opposed
    /// to the person closing one window, which leaves the rest open and the session without it.
    /// UI thread only.
    /// </summary>
    public bool Quitting => Gate.Quitting;

    /// <summary>Saves every window once, then no more: the windows closing after it keep it as it is.</summary>
    public void BeginQuit() => Gate.BeginQuit();

    /// <summary>
    /// Quits the app: every window saved once, then every window closed, hidden ones included.
    /// A window whose close throws is written down and the rest still closed; if any is left open,
    /// the app runs on and saving starts again.
    /// </summary>
    public void QuitAll()
    {
        MainForm[] windows;
        lock (_windowsLock)
            windows = _windows.ToArray();
        Gate.QuitAll(windows,
            close: w =>
            {
                if (!w.IsDisposed)
                    w.Close();
            },
            stillOpen: w => !w.IsDisposed,
            failed: ex => Diagnostics.DebugLog.WriteAlways($"quitting: a window would not close: {ex.GetType().Name}: {ex.Message}"));
    }

    /// <summary>
    /// Writes every open window to the session file. Called before a window drops
    /// itself from the list, so closing the last one still records what it held.
    /// Nothing once the app is quitting (<see cref="QuitGate"/>).
    /// </summary>
    public void SaveSession() => Gate.Save();

    private void WriteSession()
    {
        var session = SessionOf(_windows
            .Where(w => w.Tabs is not null)
            .Select(w => (w.OpenedByAgent, w.Tabs!.AllTabs, w.Tabs.ActiveTab)));
        if (session is not null)
            SessionStore.Save(session);
    }

    /// <summary>
    /// What the session file should hold, or null to leave it as it is.
    ///
    /// An agent's own window is its workspace, not the person's browsing, so it is never
    /// part of the session. And when only agent windows are left there is nothing of the
    /// person's to write: their session was saved when their own last window closed.
    /// Writing anyway is how it was lost once. The person closed their window, an agent's
    /// window was the last one open, the agent closed its own last tab, the app exited,
    /// and the exit saved "no windows" over the tabs they had.
    /// </summary>
    internal static List<SessionWindow>? SessionOf(IEnumerable<(bool OpenedByAgent, IReadOnlyList<Tab> Tabs, Tab? Active)> windows)
    {
        var saved = new List<SessionWindow>();
        bool anyOfTheirs = false;
        foreach (var (openedByAgent, tabs, active) in windows)
        {
            if (openedByAgent)
                continue;
            anyOfTheirs = true;
            var kept = tabs.Where(t => !HomePage.IsHome(t.Url)).ToList();
            if (kept.Count == 0)
                continue;
            int activeIndex = active is null ? 0 : Math.Max(0, kept.IndexOf(active));
            // The browser's own pages by their gergur:// name, not their path into this
            // install, which a moved or rebuilt Gergur no longer has.
            saved.Add(new SessionWindow(kept.Select(t => new SessionTab(
                InternalPages.Identify(t.Url) is { } page ? InternalPages.AddressOf(page) : t.Url, t.Title,
                t.Profile.Length == 0 ? null : t.Profile)).ToList(), activeIndex));
        }
        return anyOfTheirs ? saved : null;
    }
}

/// <summary>
/// The rule of a whole-app quit, apart from any window so a test can count its saves. Each window
/// saves on closing, and when the app goes as a whole they close one at a time, each save leaving
/// out the ones already gone, so the last to close was the session: a restart came back with one
/// window of several (2026-11-16). So a quit saves once as it begins and nothing after. UI thread only.
/// </summary>
internal sealed class QuitGate(Action save)
{
    public bool Quitting { get; private set; }

    /// <summary>A window's own save: made unless the app is quitting.</summary>
    public void Save()
    {
        if (!Quitting)
            save();
    }

    /// <summary>Saves once, then no more.</summary>
    public void BeginQuit()
    {
        if (Quitting)
            return;
        save();
        Quitting = true;
    }

    /// <summary>
    /// Begins the quit and closes every window, carrying on past one whose close throws. Any window
    /// still open at the end means the app is not going after all, so saving starts again: otherwise
    /// every later save of those windows would be dropped.
    /// </summary>
    public void QuitAll<T>(IReadOnlyList<T> windows, Action<T> close, Func<T, bool> stillOpen, Action<Exception> failed)
    {
        BeginQuit();
        foreach (var window in windows)
        {
            try
            {
                close(window);
            }
            catch (Exception ex)
            {
                failed(ex);
            }
        }
        if (windows.Any(stillOpen))
            Quitting = false;
    }
}
