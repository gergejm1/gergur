using Gergur.Music;

namespace Gergur.UI;

/// <summary>What the song panel says: listening still, or the answer.</summary>
/// <param name="Headline">The song's name, or what happened.</param>
/// <param name="Detail">Its artist, or what to do about it.</param>
/// <param name="Busy">Still listening: "Listen again" waits.</param>
internal sealed record SongAnswer(string Headline, string Detail, bool Busy)
{
    /// <summary>Where the answer came from: "By Shazam", "From the page's title", "Library guess"; "" for none.</summary>
    public string Source { get; init; } = "";

    /// <summary>The song's own artist ("" when none was given; <see cref="Detail"/> then shows the site).</summary>
    public string Artist { get; init; } = "";

    /// <summary>What to search YouTube for (title and artist), when a song was named.</summary>
    public string? Query { get; init; }

    /// <summary>
    /// YouTube's search for a song: opened only on the person's click, so nothing is sent
    /// before it. A search, not a video, since Shazam's answer carries no YouTube address.
    /// </summary>
    internal static string YouTubeSearch(string query)
        => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query.Length > 200 ? query[..(char.IsHighSurrogate(query[199]) ? 199 : 200)] : query);

    /// <summary>How long ago a song was named, short: "just now", "5 min ago", "3 h ago", "yesterday", "Nov 14".</summary>
    internal static string Ago(DateTime atUtc, DateTime nowUtc)
    {
        var since = nowUtc - atUtc;
        if (since < TimeSpan.FromMinutes(1))
            return "just now";
        if (since < TimeSpan.FromHours(1))
            return $"{(int)since.TotalMinutes} min ago";
        if (since < TimeSpan.FromHours(24))
            return $"{(int)since.TotalHours} h ago";
        if (since < TimeSpan.FromHours(48))
            return "yesterday";
        return atUtc.ToLocalTime().ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The songs to list under the answer: the history, newest first, without the one shown
    /// above it, at most <paramref name="most"/>.
    /// </summary>
    internal static IReadOnlyList<Gergur.Music.HeardSong> RecentRows(IReadOnlyList<Gergur.Music.HeardSong> history, SongAnswer shown, int most)
        => history.Where(h => !(shown.Query is not null && Gergur.Music.SongCatalog.SameSong(h.Title, h.Artist, shown.Headline, shown.Artist)))
            .Take(most).ToList();

    /// <summary>The line under the artist: where the answer came from and where it was heard.</summary>
    internal static string SourceLine(string source, string where)
        => source.Length == 0 ? where
            : where.Length == 0 ? source
            : source + ", " + char.ToLowerInvariant(where[0]) + where[1..];

    public static readonly SongAnswer Listening = new("Listening...", "This can take up to two minutes.", Busy: true);

    public static readonly SongAnswer NothingPlaying = new("Nothing is playing in Gergur", "Play something, then ask again.", false);

    public static readonly SongAnswer Failed = new("That did not work", "The song could not be looked up.", false);

    /// <summary>The answer to show for what the recognizer found (null: it heard nothing), and whether its library is still growing.</summary>
    internal static SongAnswer Of(Identification? found, bool growing)
    {
        if (found is null)
            return new("Could not hear that tab", "It needs to be playing, with sound.", false);
        if (found.Song is { } song)
            return new(song.Title, song.Artist.Length > 0 ? song.Artist : song.Site, false)
            {
                Artist = song.Artist,
                Source = found.ByShazam ? "By Shazam" : found.FromPage ? "From the page's title" : "Library guess",
                Query = (song.Title + " " + song.Artist).Trim(),
            };
        if (found.ByShazam)
            return new("Could not find this song", "Shazam did not know it.", false);
        string detail = found.Known == 0
            ? (growing ? "Its song library is still filling up." : "Its song library is off in the settings.")
            : $"Checked {found.Known.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} song{(found.Known == 1 ? "" : "s")}{(growing ? "; more are being added." : ".")}";
        return new("Could not find this song", detail, false);
    }
}

/// <summary>Icons for the song button, from the system icon font.</summary>
internal static class SongGlyphs
{
    public const string Listen = "\uE720";   // Microphone
}

/// <summary>
/// The beat of "still listening": rings going out from the panel's microphone, and the
/// toolbar's microphone fading between lit and plain. Still, lit and not moving, where the
/// person turned animations off in Windows ("Show animations in Windows").
/// </summary>
internal static class SongPulse
{
    /// <summary>One beat, in milliseconds.</summary>
    internal const int BeatMs = 1400;

    /// <summary>How often a beat is drawn: 25 a second, on a small part of one window.</summary>
    internal const int FrameMs = 40;

    /// <summary>How far through its beat a ring is at this moment, 0 to 1, a second ring half a beat behind.</summary>
    internal static double Phase(long ms, int ring = 0)
        => (((ms + (long)ring * BeatMs / 2) % BeatMs) + BeatMs) % BeatMs / (double)BeatMs;

    /// <summary>How strong a ring is drawn at that phase: strongest as it leaves the microphone, gone at its widest.</summary>
    internal static int Alpha(double phase) => (int)Math.Round(170 * (1 - phase));

    /// <summary>The toolbar microphone's colour at this moment: lit, fading to half way to plain and back.</summary>
    internal static Color ButtonColor(long ms, Color lit, Color plain)
    {
        double t = (1 + Math.Cos(Phase(ms) * 2 * Math.PI)) / 2;   // 1 lit, 0 half way
        double k = 0.5 + 0.5 * t;
        return Color.FromArgb(
            (int)Math.Round(plain.R + (lit.R - plain.R) * k),
            (int)Math.Round(plain.G + (lit.G - plain.G) * k),
            (int)Math.Round(plain.B + (lit.B - plain.B) * k));
    }

    /// <summary>Whether the panel's rings run: only while it is up and listening, and animations are on.</summary>
    internal static bool Runs(bool visible, bool busy, bool motion) => visible && busy && motion;

    /// <summary>Whether Windows animates things (SPI_GETCLIENTAREAANIMATION); on when it cannot be asked.</summary>
    internal static bool MotionAllowed()
    {
        try
        {
            return !SystemParametersInfoW(0x1042, 0, out int on, 0) || on != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint param, out int value, uint winIni);
}

/// <summary>
/// The panel the toolbar's microphone drops: "What song is this?" for whatever plays in
/// Gergur, on any site. Opening it starts listening; it says "Listening...", with rings
/// going out from its microphone, then the song, or that it does not know it. It never takes
/// the keyboard. Taken down while listening, it goes on listening (see MainForm.ToggleSongPanel).
/// </summary>
internal sealed class SongFlyout : FlyoutPanel
{
    private readonly Action _listen;
    private readonly Action<string> _openYouTube;
    private HotSpot? _youTube;
    private readonly Action _clearHistory;
    private IReadOnlyList<Gergur.Music.HeardSong> _history = [];
    private readonly List<(HotSpot Spot, Gergur.Music.HeardSong Song)> _rows = new();
    private Rectangle _recentHeader;
    private HotSpot? _clear;
    private bool _confirmClear;

    /// <summary>How many earlier songs the panel lists; the rest stay in the file.</summary>
    internal const int RecentShown = 5;
    private Font _bold = null!;
    private Font _small = null!;
    private Font _icons = null!;
    private SongAnswer _answer = SongAnswer.Listening;
    private string _where = "";
    private Rectangle _header;
    private Rectangle _info;
    private Rectangle _badge;
    private HotSpot? _again;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = SongPulse.FrameMs };
    private bool _motion = true;

    /// <param name="listen">Listens again to whatever plays.</param>
    /// <param name="openYouTube">Opens YouTube's search for the song named (title and artist).</param>
    /// <param name="clearHistory">Forgets the songs named so far (Clear, beside "Earlier").</param>
    public SongFlyout(Action listen, Action<string> openYouTube, Action? clearHistory = null)
    {
        _listen = listen;
        _openYouTube = openYouTube;
        _clearHistory = clearHistory ?? (() => { });
        EnsureFonts();
        AccessibleName = "What song is this?";
        _pulse.Tick += (_, _) => Invalidate(PulseBounds);
    }

    /// <summary>Whether its rings are going out now.</summary>
    internal bool Pulsing => _pulse.Enabled;

    /// <summary>Where the rings are drawn: the microphone and as far as they go.</summary>
    private Rectangle PulseBounds => Rectangle.Inflate(_badge, S(14), S(14));

    private void UpdatePulse()
    {
        bool on = SongPulse.Runs(Visible, _answer.Busy, _motion);
        if (_pulse.Enabled != on)
            _pulse.Enabled = on;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (Visible)
            _motion = SongPulse.MotionAllowed();
        else
            _confirmClear = false;
        base.OnVisibleChanged(e);
        UpdatePulse();
    }

    protected override bool TakesFocus => false;

    internal SongAnswer Answer => _answer;

    /// <summary>Where it listened, as shown under the answer.</summary>
    internal string Where => _where;

    protected override void MakeFonts()
    {
        base.MakeFonts();
        _bold?.Dispose();
        _small?.Dispose();
        _icons?.Dispose();
        _bold = MakeFont("Segoe UI Semibold", 10.5f);
        _small = MakeFont("Segoe UI", 8.5f);
        _icons = MakeIconFont(13f);
    }

    public void ShowFromButton(Form owner, Control button) => ShowFrom(owner, button);

    /// <summary>The songs named before, newest first, listed under the answer.</summary>
    public void SetHistory(IReadOnlyList<Gergur.Music.HeardSong> history)
    {
        _history = history.ToList();
        if (Visible)
            Relayout();
    }

    private void ClearPressed()
    {
        if (!_confirmClear)
        {
            _confirmClear = true;
            Relayout();
            return;
        }
        _confirmClear = false;
        _clearHistory();
    }

    /// <summary>The earlier songs listed now, for tests.</summary>
    internal IReadOnlyList<Gergur.Music.HeardSong> Listed => _rows.Select(r => r.Song).ToList();

    /// <summary>Puts up what it is doing or what it found, and where (a site, "" for nowhere).</summary>
    public void SetAnswer(SongAnswer answer, string where)
    {
        if (answer == _answer && where == _where)
            return;
        _answer = answer;
        _where = where;
        UpdatePulse();
        if (Visible)
            Relayout();
    }

    protected override Size LayOut()
    {
        int width = S(320);
        int pad = S(8);
        int y = pad;
        _header = new Rectangle(S(16), y, width - S(32), S(28));
        y += _header.Height;
        _info = new Rectangle(S(16), y, width - S(32), S(60));
        _badge = new Rectangle(_info.X, _info.Y + (_info.Height - S(40)) / 2, S(40), S(40));
        y += _info.Height + S(8);

        // Earlier songs, each opening YouTube's search for it on a click.
        _rows.Clear();
        _clear = null;
        _recentHeader = Rectangle.Empty;
        var rows = SongAnswer.RecentRows(_history, _answer, RecentShown);
        if (rows.Count > 0)
        {
            _recentHeader = new Rectangle(S(16), y, width - S(32), S(18));
            // Two clicks: the first asks, the second forgets, so a slip above the first row loses nothing.
            _clear = new HotSpot(new Rectangle(width - pad - S(72), y - S(2), S(72), S(22)), ClearPressed, _confirmClear ? "Clear all?" : "Clear",
                Tip: _confirmClear ? "Click again to forget every song named." : "Forgets the songs listed here.", KeepOpen: true);
            AddSpot(_clear);
            y += _recentHeader.Height + S(2);
            foreach (var song in rows)
            {
                string spoken = song.Artist.Length > 0 ? song.Title + " by " + song.Artist : song.Title;
                string search = (song.Title + " " + song.Artist).Trim();
                var spot = new HotSpot(new Rectangle(pad, y, width - pad * 2, S(26)), () => _openYouTube(search), spoken,
                    Tip: "Find it on YouTube");
                AddSpot(spot);
                _rows.Add((spot, song));
                y += spot.Bounds.Height;
            }
            y += S(6);
        }
        _youTube = null;
        if (!_answer.Busy && _answer.Query is { Length: > 0 } query)
        {
            int half = (width - pad * 2 - S(4)) / 2;
            _youTube = new HotSpot(new Rectangle(pad, y, half, S(36)), () => _openYouTube(query), "Find on YouTube",
                Tip: "Opens YouTube's search for this song in a new tab.");
            AddSpot(_youTube);
            _again = new HotSpot(new Rectangle(pad + half + S(4), y, width - pad * 2 - half - S(4), S(36)), _listen, "Listen again", KeepOpen: true);
        }
        else
        {
            _again = new HotSpot(new Rectangle(pad, y, width - pad * 2, S(36)), _answer.Busy ? null : _listen, "Listen again", KeepOpen: true);
        }
        AddSpot(_again);
        y += _again.Bounds.Height + pad;
        return new Size(width, y);
    }

    protected override void PaintContent(Graphics g)
    {
        DrawLabel(g, "What song is this?", _small, _header, Theme.TextDim);

        var badge = _badge;
        var old = g.SmoothingMode;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (_answer.Busy && _motion)
        {
            long now = Environment.TickCount64;
            for (int ring = 0; ring < 2; ring++)
            {
                double phase = SongPulse.Phase(now, ring);
                int grow = (int)Math.Round(S(12) * phase);
                using var pen = new Pen(Color.FromArgb(SongPulse.Alpha(phase), Theme.Accent), S(2));
                g.DrawEllipse(pen, Rectangle.Inflate(badge, grow, grow));
            }
        }
        using (var fill = new SolidBrush(_answer.Busy ? Theme.Accent : Theme.TabHover))
            g.FillEllipse(fill, badge);
        g.SmoothingMode = old;
        DrawLabel(g, SongGlyphs.Listen, _icons, badge, Theme.Text, center: true);

        int textLeft = badge.Right + S(12);
        int textWidth = _info.Right - textLeft;
        DrawLabel(g, _answer.Headline, _bold, new Rectangle(textLeft, _info.Y + S(2), textWidth, S(22)), Theme.Text);
        DrawLabel(g, _answer.Detail, _small, new Rectangle(textLeft, _info.Y + S(24), textWidth, S(18)), Theme.TextDim);
        DrawLabel(g, SongAnswer.SourceLine(_answer.Source, _where), _small, new Rectangle(textLeft, _info.Y + S(42), textWidth, S(18)), Theme.TextDim);

        if (!_recentHeader.IsEmpty)
        {
            DrawLabel(g, "Earlier", _small, _recentHeader, Theme.TextDim);
            if (_clear is { } clear)
            {
                PaintHover(g, clear);
                DrawLabel(g, clear.Spoken, _small, clear.Bounds, Theme.TextDim, center: true);
            }
            var now = DateTime.UtcNow;
            foreach (var (spot, song) in _rows)
            {
                PaintHover(g, spot);
                var b = spot.Bounds;
                string ago = SongAnswer.Ago(song.AtUtc, now);
                int agoWidth = TextRenderer.MeasureText(ago, _small).Width;
                DrawLabel(g, ago, _small, new Rectangle(b.Right - S(8) - agoWidth, b.Y, agoWidth, b.Height), Theme.TextDim, right: true);
                DrawLabel(g, spot.Spoken, Font, new Rectangle(b.X + S(8), b.Y, b.Width - S(24) - agoWidth, b.Height), Theme.Text);
            }
        }

        var again = _again!;
        using (var pen = new Pen(Theme.Border))
            g.DrawLine(pen, S(12), again.Bounds.Top - S(4), Width - S(12), again.Bounds.Top - S(4));
        foreach (var spot in _youTube is null ? [again] : new[] { _youTube, again })
        {
            PaintHover(g, spot);
            DrawLabel(g, spot.Spoken, Font, new Rectangle(spot.Bounds.X + S(8), spot.Bounds.Y, spot.Bounds.Width - S(16), spot.Bounds.Height),
                spot.Enabled ? Theme.Text : Theme.TextDim, center: _youTube is not null);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pulse.Dispose();
            _bold.Dispose();
            _small.Dispose();
            _icons.Dispose();
        }
        base.Dispose(disposing);
    }
}
