using System.Drawing.Drawing2D;
using Gergur.Tabs;

namespace Gergur.UI;

/// <summary>
/// Owner-drawn tab strip: favicons, ellipsized titles, close buttons, a "+" button.
/// Sleeping (suspended/discarded) tabs draw dimmed with a moon glyph - the memory
/// policy is visible at a glance.
/// </summary>
public sealed class TabStripControl : Control
{
    private const int MaxTabWidth = 240;
    private const int MinTabWidth = 56;

    private TabManager? _tabs;
    private readonly List<Rectangle> _tabRects = new();
    private readonly List<Rectangle> _closeRects = new();
    private Rectangle _newTabRect;
    private int _hoverIndex = -1;
    private bool _hoverClose;
    private bool _hoverNewTab;

    // Drag-to-reorder state.
    private int _pressIndex = -1;     // tab the left button went down on
    private int _pressX;
    private int _pressY;              // where it went down (to detect drag threshold)
    private bool _dragging;
    private int _dragX;               // current cursor x while dragging
    private int _dropIndex = -1;      // where the dragged tab would land
    private bool _dragOutside;        // dragged clear of the strip: dropping tears the tab off

    public event EventHandler<Tab>? TabClicked;
    public event EventHandler<Tab>? TabCloseClicked;
    public event EventHandler? NewTabClicked;
    /// <summary>Raised when a tab is right-clicked, with where on the screen, for its menu.</summary>
    public event EventHandler<(Tab Tab, Point ScreenLocation)>? TabMenuRequested;
    /// <summary>Raised when the new tab button is right-clicked, for the profiles to open one in.</summary>
    public event EventHandler<Point>? NewTabMenuRequested;

    /// <summary>The colour of a browser profile's tabs, by its id; null for the default profile, which is not marked.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<string, Color?> ProfileColor { get; set; } = _ => null;

    /// <summary>
    /// The strip's own colours tinted for the browser profile of the tab in front: its
    /// background, and the active tab's fill, which is the toolbar's. Null for the theme's.
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public (Color Strip, Color Active)? Tint
    {
        get => _tint;
        set
        {
            if (_tint == value)
                return;
            _tint = value;
            BackColor = value?.Strip ?? Theme.TabStripBg;
            Invalidate();
        }
    }
    private (Color Strip, Color Active)? _tint;
    /// <summary>Raised when a tab is dragged to a new position (fromIndex, toIndex).</summary>
    public event EventHandler<(int From, int To)>? TabReordered;
    /// <summary>Raised when a tab is dropped clear of the strip: it lands in whatever
    /// window's strip is under the cursor, or becomes a window of its own.</summary>
    public event EventHandler<(Tab Tab, Point ScreenLocation)>? TabTornOff;
    /// <summary>Raised as a tab is dragged, so the window can light up another window's
    /// strip as a drop target.</summary>
    public event EventHandler<Point>? TabDragMoved;
    /// <summary>Raised when any drag ends, so stale drop indicators can be cleared.</summary>
    public event EventHandler? TabDragEnded;

    /// <summary>The window's own buttons, which this strip draws now that the system title bar is gone.</summary>
    public event EventHandler? MinimizeClicked;
    public event EventHandler? MaximizeClicked;
    public event EventHandler? CloseWindowClicked;

    private WindowButton _captionHover;
    private WindowButton _captionPressed;
    private bool _windowMaximized;

    /// <summary>Whether the window is maximised, which decides if the middle button reads "maximise" or "restore".</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool WindowMaximized
    {
        get => _windowMaximized;
        set
        {
            if (_windowMaximized == value)
                return;
            _windowMaximized = value;
            Invalidate();
        }
    }

    /// <summary>
    /// Asked, with a screen point, whether that point is over another window's tab strip.
    ///
    /// The margin that stops a shaky hand tearing a tab out also covers the first few
    /// pixels past the edge, and with two maximised windows on side by side monitors the
    /// other window's strip starts right there. Without this, letting go just across the
    /// monitor boundary, on top of the other strip that was lit up to accept it, still
    /// reordered the tab in its own window: to the front when the other monitor is on
    /// the left, which is the bug as it was first reported.
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<Point, bool>? IsOverAnotherStrip { get; set; }

    private int _externalDropIndex = -1;

    private bool _agentWindow;
    private Font? _agentBadgeFont;

    /// <summary>
    /// Whether this strip is an agent's window, so every tab in it wears the AGENT pill. A
    /// tab an agent opened in one of the person's windows wears it on its own
    /// (<see cref="Tab.AgentName"/>).
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AgentWindow
    {
        get => _agentWindow;
        set
        {
            if (_agentWindow == value)
                return;
            _agentWindow = value;
            Invalidate();
        }
    }

    /// <summary>Whether a tab wears the AGENT pill: every tab of an agent's window, and any tab an agent opened.</summary>
    internal static bool ShowsAgentBadge(bool agentWindow, string? agentName) => agentWindow || agentName != null;

    /// <summary>This strip in screen coordinates, for cross-window hit testing.</summary>
    public Rectangle ScreenBounds => RectangleToScreen(ClientRectangle);

    /// <summary>Insertion slot for a screen point over this strip; Count means "append".</summary>
    public int DropIndexForScreen(Point screen)
    {
        var point = PointToClient(screen);
        for (int i = 0; i < _tabRects.Count; i++)
        {
            if (point.X < _tabRects[i].Left + _tabRects[i].Width / 2)
                return i;
        }
        return _tabRects.Count;
    }

    /// <summary>Shows an insertion bar for a tab being dragged in from another window.</summary>
    public void ShowExternalDrop(int index)
    {
        if (_externalDropIndex == index)
            return;
        _externalDropIndex = index;
        Invalidate();
    }

    public void ClearExternalDrop() => ShowExternalDrop(-1);

    public TabStripControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.TabStripBg;
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        _agentBadgeFont?.Dispose();   // in points, but made again so it follows the new scale
        _agentBadgeFont = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _agentBadgeFont?.Dispose();
            _agentBadgeFont = null;
        }
        base.Dispose(disposing);
    }

    public void Bind(TabManager tabs)
    {
        _tabs = tabs;
        tabs.Changed += (_, _) => Invalidate();
        Invalidate();
    }

    private int S(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_tint?.Strip ?? Theme.TabStripBg);
        _tabRects.Clear();
        _closeRects.Clear();

        var tabs = _tabs?.Tabs;
        int newTabSize = S(28);
        int margin = S(8);
        int y = S(7);
        // Down to the bottom edge, so the active tab runs straight into the toolbar.
        int tabHeight = Height - y;

        int count = tabs?.Count ?? 0;
        // Stops short of the window buttons, and leaves a gap before them to take hold of.
        int available = Width - newTabSize - margin * 3 - CaptionReserved();
        int tabWidth = count == 0 ? 0 : Math.Clamp(available / count, S(MinTabWidth), S(MaxTabWidth));

        int x = margin;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (tabs is not null)
        {
            int activeIndex = _tabs?.ActiveTab is { } active ? IndexOf(tabs, active) : -1;
            for (int i = 0; i < tabs.Count; i++)
            {
                var rect = new Rectangle(x, y, tabWidth, tabHeight);
                _tabRects.Add(rect);
                DrawTab(g, tabs[i], rect, i);
                // A hairline between two tabs that are both idle. Not beside the active or
                // hovered tab, whose own shape already separates it.
                bool edgeIsQuiet = i < tabs.Count - 1
                    && i != activeIndex && i + 1 != activeIndex
                    && i != _hoverIndex && i + 1 != _hoverIndex;
                if (edgeIsQuiet)
                {
                    using var pen = new Pen(Theme.Border);
                    g.DrawLine(pen, rect.Right, rect.Top + S(10), rect.Right, rect.Bottom - S(10));
                }
                x += tabWidth;
            }
        }

        _newTabRect = new Rectangle(x + S(6), y + (tabHeight - newTabSize) / 2 - S(2), newTabSize, newTabSize);
        DrawNewTabButton(g);

        // Drop indicator: a vertical accent bar at the insertion point while dragging.
        if (_dragging && _dropIndex >= 0 && _dropIndex < _tabRects.Count)
        {
            var target = _tabRects[_dropIndex];
            int barX = _dropIndex <= _pressIndex ? target.Left - S(3) : target.Right + S(1);
            using var pen = new Pen(Theme.Accent, S(3));
            g.DrawLine(pen, barX, y, barX, y + tabHeight);
        }
        // Same bar for a tab being dragged in from another window, where this strip
        // has no drag of its own to track.
        if (_externalDropIndex >= 0)
        {
            int barX = _externalDropIndex < _tabRects.Count
                ? _tabRects[_externalDropIndex].Left - S(3)
                : _tabRects.Count > 0 ? _tabRects[^1].Right + S(1) : margin;
            using var pen = new Pen(Theme.Accent, S(3));
            g.DrawLine(pen, barX, y, barX, y + tabHeight);
        }

        DrawCaptionButtons(g);
    }

    private int CaptionReserved()
        => CaptionButtons.Reserved(S(CaptionButtons.WidthAt96), S(CaptionButtons.GrabGapAt96));

    private Rectangle[] CaptionLayout()
        => CaptionButtons.Layout(Width, S(CaptionButtons.WidthAt96), S(CaptionButtons.HeightAt96));

    private WindowButton CaptionAt(Point location) => CaptionButtons.HitTest(CaptionLayout(), location);

    /// <summary>The close button's fill under the pointer: the red Windows uses for it, which is what a person expects there.</summary>
    internal static readonly Color CaptionCloseHover = Color.FromArgb(232, 17, 35);
    internal static readonly Color CaptionClosePressed = Color.FromArgb(241, 112, 122);

    private void DrawCaptionButtons(Graphics g)
    {
        var rects = CaptionLayout();
        WindowButton[] kinds = [WindowButton.Minimize, WindowButton.Maximize, WindowButton.Close];
        var smoothing = g.SmoothingMode;
        // Straight lines of one pixel: antialiased they land between pixels and go grey.
        g.SmoothingMode = SmoothingMode.None;
        for (int i = 0; i < kinds.Length; i++)
        {
            bool hover = _captionHover == kinds[i];
            bool pressed = hover && _captionPressed == kinds[i];
            if (hover)
            {
                Color fill = kinds[i] == WindowButton.Close
                    ? (pressed ? CaptionClosePressed : CaptionCloseHover)
                    : (pressed ? Theme.TabActive : Theme.TabHover);
                using var brush = new SolidBrush(fill);
                g.FillRectangle(brush, rects[i]);
            }
            DrawCaptionGlyph(g, kinds[i], rects[i], hover && kinds[i] == WindowButton.Close ? Color.White : Theme.Text);
        }
        g.SmoothingMode = smoothing;
    }

    private void DrawCaptionGlyph(Graphics g, WindowButton kind, Rectangle rect, Color color)
    {
        using var pen = new Pen(color, Math.Max(1f, S(1)));
        int size = S(10);
        int half = size / 2;
        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        switch (kind)
        {
            case WindowButton.Minimize:
                g.DrawLine(pen, cx - half, cy, cx + half, cy);
                break;
            case WindowButton.Maximize when !_windowMaximized:
                g.DrawRectangle(pen, cx - half, cy - half, size, size);
                break;
            case WindowButton.Maximize:
            {
                // Two squares, the front one lower and to the left, with the back one showing
                // only the two edges that stick out past it.
                int side = size - S(2);
                int lift = S(2);
                var front = new Rectangle(cx - half, cy - half + lift, side, side);
                var back = new Rectangle(front.Left + lift, front.Top - lift, side, side);
                g.DrawRectangle(pen, front);
                g.DrawLine(pen, back.Left, back.Top, back.Right, back.Top);
                g.DrawLine(pen, back.Left, back.Top, back.Left, front.Top);
                g.DrawLine(pen, back.Right, back.Top, back.Right, back.Bottom);
                g.DrawLine(pen, front.Right, back.Bottom, back.Right, back.Bottom);
                break;
            }
            case WindowButton.Close:
                g.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
                g.DrawLine(pen, cx + half, cy - half, cx - half, cy + half);
                break;
        }
    }

    /// <summary>
    /// Whether this point is bare strip: not a tab, not the "+", not a window button.
    /// Dragging it moves the window and double clicking it maximises, as the title bar did,
    /// which is why the window asks. Anything that is clickable has to answer false, or the
    /// click would start a window drag instead.
    /// </summary>
    internal bool IsCaptionArea(Point location)
    {
        if (!ClientRectangle.Contains(location))
            return false;
        if (_newTabRect.Contains(location))
            return false;
        if (HitTestTab(location) >= 0)
            return false;
        return CaptionAt(location) == WindowButton.None;
    }

    /// <summary>
    /// Lets the window answer where the pointer is over the top edge or bare strip, which is
    /// what makes them resize and drag. A child's own hit test would otherwise say "client"
    /// for all of it and the window would never be asked.
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WindowFrame.WM_NCHITTEST && FindForm() is MainForm form)
        {
            var inForm = form.PointToClient(WindowFrame.PointFrom(m.LParam));
            if (form.FrameHit(WindowFrame.HTCLIENT, inForm) != WindowFrame.HTCLIENT)
            {
                m.Result = (IntPtr)WindowFrame.HTTRANSPARENT;
                return;
            }
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// The colour of the close cross. Dark on the hovered disc, light everywhere else.
    ///
    /// The disc was lightened when the theme went red so it would stand out against the
    /// chrome, and that left the near-white cross on it at 2.76:1, under the 3:1 a
    /// control needs. Against the same disc the darkest chrome colour reads 6.33:1.
    /// Separated from the drawing so the ratio can be measured rather than described.
    /// </summary>
    internal static Color CloseGlyphColor(bool hovered, bool sleeping)
        => hovered ? Theme.TabStripBg : sleeping ? Theme.TextDim : Theme.Text;

    private void DrawTab(Graphics g, Tab tab, Rectangle rect, int index)
    {
        bool isActive = _tabs?.ActiveTab == tab;
        bool isHover = index == _hoverIndex;
        bool isSleeping = tab.State is TabState.Suspended or TabState.Discarded;

        if (isActive)
        {
            // Rounded at the top and square at the bottom edge, in the toolbar's colour, so
            // the tab and the toolbar under it are one surface.
            using var path = TopRounded(rect, S(9));
            using var brush = new SolidBrush(_tint?.Active ?? Theme.TabActiveFill);
            g.FillPath(brush, path);
            // The crimson mark that says which tab this is, short and centred on the top.
            int markWidth = Math.Min(S(28), rect.Width / 3);
            using var mark = new SolidBrush(Theme.Accent);
            using var markPath = RoundedRect(new Rectangle(rect.Left + (rect.Width - markWidth) / 2, rect.Top, markWidth, S(3)), S(1));
            g.FillPath(mark, markPath);
        }
        else if (isHover)
        {
            var lifted = Rectangle.FromLTRB(rect.Left + S(3), rect.Top + S(3), rect.Right - S(3), rect.Bottom - S(6));
            using var path = RoundedRect(lifted, S(8));
            using var brush = new SolidBrush(Theme.TabBg);
            g.FillPath(brush, path);
        }

        int pad = S(12);
        int iconSize = S(16);
        int textLeft = rect.Left + pad;

        // A tab in a browser profile other than the default is underlined in its colour, so
        // which account a page is signed in as shows at a glance.
        if (ProfileColor(tab.Profile) is { } profileColor)
        {
            int bottom = isActive ? rect.Bottom - S(3) : rect.Bottom - S(6);
            using var line = new SolidBrush(profileColor);
            using var linePath = RoundedRect(Rectangle.FromLTRB(rect.Left + S(8), bottom, rect.Right - S(8), bottom + S(3)), S(1));
            g.FillPath(line, linePath);
        }

        if (tab.Favicon is { } favicon)
        {
            try
            {
                int visible = isActive ? rect.Height : rect.Height - S(3);
                var iconRect = new Rectangle(rect.Left + pad, rect.Top + (visible - iconSize) / 2, iconSize, iconSize);
                g.DrawImage(favicon, iconRect);
                textLeft = iconRect.Right + S(6);
            }
            catch { }
        }

        // AGENT, in white on the agent's blue, before the title: only where there is room
        // for some of the title after it as well.
        if (ShowsAgentBadge(_agentWindow, tab.AgentName) && rect.Width >= S(110))
        {
            _agentBadgeFont ??= new Font("Segoe UI", 7f, FontStyle.Bold);
            const string badge = "AGENT";
            var size = TextRenderer.MeasureText(g, badge, _agentBadgeFont, Size.Empty, TextFormatFlags.NoPadding);
            int visible = isActive ? rect.Height : rect.Height - S(3);
            int height = size.Height + S(2);
            var badgeRect = new Rectangle(textLeft, rect.Top + (visible - height) / 2, size.Width + S(10), height);
            using (var fill = new SolidBrush(Theme.Agent))
            using (var path = RoundedRect(badgeRect, Math.Max(1, height / 2)))
                g.FillPath(fill, path);
            TextRenderer.DrawText(g, badge, _agentBadgeFont, badgeRect, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            textLeft = badgeRect.Right + S(6);
        }

        bool showClose = isActive || isHover || rect.Width > S(110);
        int closeSize = S(18);
        Rectangle closeRect = Rectangle.Empty;
        if (showClose && rect.Width >= S(70))
        {
            closeRect = new Rectangle(rect.Right - closeSize - S(9), rect.Top + (rect.Height - closeSize) / 2 - (isActive ? 0 : S(1)), closeSize, closeSize);
            bool closeHovered = isHover && _hoverClose;
            if (closeHovered)
            {
                using var brush = new SolidBrush(Theme.CloseHover);
                g.FillEllipse(brush, closeRect);
            }
            // Vector ×: text glyphs never center; two strokes always do.
            var glyphColor = CloseGlyphColor(closeHovered, isSleeping);
            using var closePen = new Pen(glyphColor, Math.Max(1.4f, S(3) / 2f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            var cross = Rectangle.Inflate(closeRect, -S(6), -S(6));
            g.DrawLine(closePen, cross.Left, cross.Top, cross.Right, cross.Bottom);
            g.DrawLine(closePen, cross.Right, cross.Top, cross.Left, cross.Bottom);
        }
        while (_closeRects.Count < index)
            _closeRects.Add(Rectangle.Empty);
        _closeRects.Add(closeRect);

        string title = tab.Title;
        if (isSleeping)
            title = "☾ " + title; // ☾ sleeping/parked marker
        else if (tab.IsMuted)
            title = "⊘ " + title; // ⊘ silenced, whether or not it is making noise
        else if (tab.IsPlayingAudio)
            title = "♪ " + title; // ♪

        int textRight = closeRect.IsEmpty ? rect.Right - pad : closeRect.Left - S(4);
        // Centred on the part of the tab that shows, above the lip an idle one keeps clear.
        int textBottom = isActive ? rect.Bottom : rect.Bottom - S(3);
        var textRect = Rectangle.FromLTRB(textLeft, rect.Top, Math.Max(textLeft + 1, textRight), textBottom);
        // Idle tabs are a step quieter than the one being looked at, so the eye lands there.
        TextRenderer.DrawText(g, title, Font, textRect,
            isSleeping || !(isActive || isHover) ? Theme.TextDim : Theme.Text,
            TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }

    private void DrawNewTabButton(Graphics g)
    {
        if (_hoverNewTab)
        {
            using var brush = new SolidBrush(Theme.TabBg);
            g.FillEllipse(brush, _newTabRect);
        }
        using var pen = new Pen(Theme.Text, Math.Max(1.4f, S(3) / 2f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        var inner = Rectangle.Inflate(_newTabRect, -S(8), -S(8));
        int cx = _newTabRect.Left + _newTabRect.Width / 2;
        int cy = _newTabRect.Top + _newTabRect.Height / 2;
        g.DrawLine(pen, inner.Left, cy, inner.Right, cy);
        g.DrawLine(pen, cx, inner.Top, cx, inner.Bottom);
    }

    /// <summary>Rounded top corners, square bottom ones: a tab sitting on the toolbar.</summary>
    private static GraphicsPath TopRounded(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddLine(rect.Right, rect.Bottom, rect.X, rect.Bottom);
        path.CloseFigure();
        return path;
    }

    private static int IndexOf(IReadOnlyList<Tab> tabs, Tab tab)
    {
        for (int i = 0; i < tabs.Count; i++)
            if (tabs[i] == tab)
                return i;
        return -1;
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        // Drag-to-reorder: once the press has moved past a small threshold, track it.
        if (e.Button == MouseButtons.Left && _pressIndex >= 0)
        {
            if (!_dragging && TabDrag.HasBegun(new Point(_pressX, _pressY), e.Location, S(6)))
                _dragging = true;
            if (_dragging)
            {
                _dragX = e.X;
                // Pulled clear of the strip: stop offering a drop slot here, because
                // releasing lands the tab in another window or makes a new one.
                _dragOutside = TabDrag.IsOutside(
                    e.Location, Size, S(28),
                    overAnotherStrip: IsOverAnotherStrip?.Invoke(PointToScreen(e.Location)) ?? false);
                // No slot unless releasing would actually reorder, or the bar promises a
                // move that mouse-up refuses: a drift straight down inside the strip arms
                // the drag for tear-off but is still a click.
                _dropIndex = _dragOutside
                    || !TabDrag.ShouldReorder(new Point(_pressX, _pressY), e.Location, S(6))
                    ? -1
                    : DropIndexFor(e.X);
                Cursor = _dragOutside ? Cursors.Hand : Cursors.SizeAll;
                TabDragMoved?.Invoke(this, PointToScreen(e.Location));
                Invalidate();
                return;
            }
        }

        var caption = CaptionAt(e.Location);
        if (caption != _captionHover)
        {
            _captionHover = caption;
            Invalidate();
        }

        int newHover = HitTestTab(e.Location);
        bool newHoverClose = newHover >= 0 && newHover < _closeRects.Count && _closeRects[newHover].Contains(e.Location);
        bool newHoverNewTab = _newTabRect.Contains(e.Location);
        if (newHover != _hoverIndex || newHoverClose != _hoverClose || newHoverNewTab != _hoverNewTab)
        {
            _hoverIndex = newHover;
            _hoverClose = newHoverClose;
            _hoverNewTab = newHoverNewTab;
            Cursor = newHover >= 0 || newHoverNewTab ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverIndex = -1;
        _hoverClose = _hoverNewTab = false;
        _captionHover = WindowButton.None;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        // The window's buttons first, and whether or not there are tabs to bind to.
        if (e.Button == MouseButtons.Left && CaptionAt(e.Location) is var button and not WindowButton.None)
        {
            _captionPressed = button;
            Invalidate();
            return;
        }

        var tabs = _tabs?.Tabs;
        if (tabs is null)
            return;

        if (e.Button == MouseButtons.Left && _newTabRect.Contains(e.Location))
        {
            NewTabClicked?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (e.Button == MouseButtons.Right && _newTabRect.Contains(e.Location))
        {
            NewTabMenuRequested?.Invoke(this, PointToScreen(e.Location));
            return;
        }

        int index = HitTestTab(e.Location);
        if (index < 0 || index >= tabs.Count)
            return;
        var tab = tabs[index];

        if (e.Button == MouseButtons.Middle)
        {
            TabCloseClicked?.Invoke(this, tab);
            return;
        }
        if (e.Button == MouseButtons.Right)
        {
            TabMenuRequested?.Invoke(this, (tab, PointToScreen(e.Location)));
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            // Close button wins immediately; otherwise arm a possible drag and
            // decide click-vs-drag on mouse up.
            if (index < _closeRects.Count && _closeRects[index].Contains(e.Location))
            {
                TabCloseClicked?.Invoke(this, tab);
                return;
            }
            _pressIndex = index;
            _pressX = e.X;
            _pressY = e.Y;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        // A button acts on release, over the one it went down on: pressing it and sliding
        // off is how a click is taken back.
        if (e.Button == MouseButtons.Left && _captionPressed != WindowButton.None)
        {
            var pressed = _captionPressed;
            _captionPressed = WindowButton.None;
            Invalidate();
            if (CaptionAt(e.Location) == pressed)
            {
                switch (pressed)
                {
                    case WindowButton.Minimize:
                        MinimizeClicked?.Invoke(this, EventArgs.Empty);
                        break;
                    case WindowButton.Maximize:
                        MaximizeClicked?.Invoke(this, EventArgs.Empty);
                        break;
                    case WindowButton.Close:
                        CloseWindowClicked?.Invoke(this, EventArgs.Empty);
                        break;
                }
            }
            return;
        }

        var tabs = _tabs?.Tabs;
        try
        {
            if (e.Button != MouseButtons.Left || tabs is null || _pressIndex < 0)
                return;

            if (_dragging && _dragOutside && _pressIndex < tabs.Count)
                TabTornOff?.Invoke(this, (tabs[_pressIndex], PointToScreen(e.Location)));
            else if (_dragging && _dropIndex >= 0 && _dropIndex != _pressIndex
                && TabDrag.ShouldReorder(new Point(_pressX, _pressY), e.Location, S(6)))
                TabReordered?.Invoke(this, (_pressIndex, _dropIndex));
            else if (_pressIndex < tabs.Count)
                TabClicked?.Invoke(this, tabs[_pressIndex]); // it was a plain click
        }
        finally
        {
            bool wasDragging = _dragging;
            _pressIndex = -1;
            _dragging = false;
            _dragOutside = false;
            _dropIndex = -1;
            Cursor = Cursors.Default;
            Invalidate();
            if (wasDragging)
                TabDragEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private int DropIndexFor(int x)
    {
        // Land before the first tab whose horizontal center is past the cursor.
        for (int i = 0; i < _tabRects.Count; i++)
        {
            if (x < _tabRects[i].Left + _tabRects[i].Width / 2)
                return i;
        }
        return _tabRects.Count - 1;
    }

    private int HitTestTab(Point location)
    {
        for (int i = 0; i < _tabRects.Count; i++)
        {
            if (_tabRects[i].Contains(location))
                return i;
        }
        return -1;
    }
}
