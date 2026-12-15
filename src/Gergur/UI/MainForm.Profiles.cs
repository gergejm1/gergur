using Gergur.App;
using Gergur.Data;
using Gergur.Diagnostics;
using Gergur.Tabs;

namespace Gergur.UI;

/// <summary>
/// Browser profiles in the window: the tab strip's colour for them, and the menus that open a
/// tab in one (the + button's right-click, a tab's right-click, the main menu). See "Profiles"
/// in CLAUDE.md.
/// </summary>
public sealed partial class MainForm
{
    /// <summary>The colour a profile's tabs are underlined in; null for the default profile.</summary>
    private Color? ProfileColorOf(string id)
    {
        if (id.Length == 0 || _session?.Profiles.Find(id) is not { } profile)
            return null;
        try
        {
            return ColorTranslator.FromHtml(profile.Color);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ the profile button and the tint

    /// <summary>A person glyph, in the Segoe icon fonts.</summary>
    internal const string ProfileGlyph = "\uE77B";

    /// <summary>How much of a profile's colour goes into the toolbar and the tab strip.</summary>
    internal const float ToolbarTint = 0.24f, StripTint = 0.16f;

    private GlyphButton _profileButton = null!;
    private readonly ToolTip _profileTip = new();
    private string? _chromeProfileShown;
    private Color? _chromeColorShown;

    private GlyphButton MakeProfileButton()
    {
        var button = new GlyphButton(ProfileGlyph)
        {
            Location = new Point(0, 7),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            AccessibleName = "Profile",
        };
        button.Click += (_, _) =>
        {
            // The press that closed its menu was this click: it toggles it shut, not back open.
            if (MenuDismiss.JustClosedByPress(DateTime.UtcNow, MenuDismiss.ClosedByPressAtUtc))
                return;
            ShowNewTabMenu(Point.Empty, button.RectangleToScreen(button.ClientRectangle));
        };
        _profileTip.SetToolTip(button, "Profile: Default. Click to open a tab in another profile.");
        return button;
    }

    /// <summary>The bookmarks of the profile of the tab in front: each profile's are its own.</summary>
    private BookmarkStore? ShownBookmarks => _session?.Bookmarks.For(Tabs?.ActiveTab?.Profile);

    // Whose bookmarks the bar is showing, so it is refilled only when that changes (UpdateChrome
    // runs on every title change) or the list itself does.
    private string? _barProfile;

    /// <summary>Fills the bookmarks bar with the bookmarks of the profile of the tab in front.</summary>
    private void SyncBookmarksBar(bool force = false)
    {
        if (_session is null)
            return;
        string profile = Tabs?.ActiveTab?.Profile ?? "";
        if (!force && profile == _barProfile)
            return;
        _barProfile = profile;
        _bookmarksBar.SetBookmarks(_session.Bookmarks.For(profile).Items);
    }

    /// <summary>
    /// The window's chrome for the profile of the tab in front: the profile button in its
    /// colour with its name, and the toolbar, bookmarks bar and tab strip tinted with it, and
    /// the bookmarks bar showing that profile's bookmarks. The default profile has the theme's
    /// own colours. Cheap when nothing changed.
    /// </summary>
    private void UpdateProfileChrome(Tab? active)
    {
        SyncBookmarksBar();
        if (_profileButton is null)
            return;
        string id = active?.Profile ?? "";
        Color? color = ProfileColorOf(id);
        if (id == _chromeProfileShown && color == _chromeColorShown)
            return;
        _chromeProfileShown = id;
        _chromeColorShown = color;

        string name = ProfileNameOf(id);
        _profileButton.GlyphColor = color ?? Theme.Text;
        _profileButton.AccessibleName = "Profile: " + name;
        _profileTip.SetToolTip(_profileButton, $"Profile: {name}. Click to open a tab in a profile.");

        Color toolbar = color is { } c ? Blend(Theme.ToolbarBg, c, ToolbarTint) : Theme.ToolbarBg;
        _toolbar.BackColor = toolbar;
        foreach (Control child in _toolbar.Controls)
        {
            if (child is GlyphButton or AddressPill)
                child.BackColor = toolbar;
        }
        // Every child of the toolbar is made in the constructor; one added later would need
        // tinting here too.
        _bookmarksBar.BackColor = toolbar;
        _tabStrip.Tint = color is { } t ? (Blend(Theme.TabStripBg, t, StripTint), toolbar) : null;
        _bookmarksBar.EdgeColor = _tabStrip.Tint?.Strip ?? Theme.TabStripBg;
        _toolbar.Invalidate(true);
        _bookmarksBar.Invalidate();
    }

    /// <summary><paramref name="amount"/> of <paramref name="tint"/> mixed into <paramref name="baseColor"/>.</summary>
    internal static Color Blend(Color baseColor, Color tint, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        int Mix(int a, int b) => (int)Math.Round(a + (b - a) * amount);
        return Color.FromArgb(255, Mix(baseColor.R, tint.R), Mix(baseColor.G, tint.G), Mix(baseColor.B, tint.B));
    }

    /// <summary>What the person calls a profile.</summary>
    internal string ProfileNameOf(string id)
        => id.Length == 0 ? "Default" : _session?.Profiles.Find(id)?.Name ?? "Default";

    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnProfilesChanged(sender, e));
            return;
        }
        _tabStrip.Invalidate();
        // A renamed or recoloured profile shows at once in the window's chrome too.
        _chromeProfileShown = null;
        UpdateProfileChrome(Tabs?.ActiveTab);
    }

    /// <summary>Opens a new tab in a profile, in front, on the home page with the address bar ready.</summary>
    private void NewTabInProfile(string profile)
    {
        ClaimForPerson();
        _ = NewTabAsync(null, profile);
    }

    /// <summary>
    /// Opens the page of <paramref name="tab"/> in another profile, next to it, and closes it,
    /// as a container's "reopen in" does: a view cannot change profile. The closed one goes on
    /// the reopen stack like any other.
    /// </summary>
    private async Task ReopenInProfileAsync(Tab tab, string profile)
    {
        if (Tabs is not { } manager || tab.Profile == profile || !manager.Tabs.Contains(tab))
            return;
        ClaimForPerson();
        string url = tab.Url;
        var opened = await manager.CreateTabAsync(url, activate: true, profile: profile);
        int from = manager.Tabs.ToList().IndexOf(opened);
        int beside = manager.Tabs.ToList().IndexOf(tab);
        if (from >= 0 && beside >= 0)
            manager.MoveTab(from, from > beside ? beside + 1 : beside);
        // Only once the page is there in the other profile: one that could not start leaves
        // the person's tab where it was, rather than only on the reopen stack.
        if (ShouldCloseAfterReopen(opened.HasView, opened.CouldNotStart) && manager.Tabs.Contains(tab))
            await CloseTabAsync(tab);
    }

    /// <summary>Whether the tab a page was reopened from is closed: only when the new one has a page.</summary>
    internal static bool ShouldCloseAfterReopen(bool openedHasView, bool openedCouldNotStart)
        => openedHasView && !openedCouldNotStart;

    // One small square per colour for the menus, kept for the life of the app: the main
    // menu's side list is built on every opening and nothing disposes its images, so making
    // new bitmaps there leaked a few each time. At most the palette and the custom colours.
    private static readonly Dictionary<int, Bitmap> Swatches = new();

    /// <summary>A small square of a profile's colour for its menu row, or none. Shared; never dispose it.</summary>
    private static Bitmap? Swatch(Color? color)
    {
        if (color is not { } c)
            return null;
        lock (Swatches)
        {
            if (Swatches.TryGetValue(c.ToArgb(), out var made))
            {
                // Still whole: a menu that disposed its items' images along with them would
                // leave a dead bitmap here, which throws as soon as it is drawn.
                try
                {
                    _ = made.Width;
                    return made;
                }
                catch (ArgumentException)
                {
                    Swatches.Remove(c.ToArgb());
                }
            }
            var bitmap = new Bitmap(12, 12);
            using (var g = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(c))
                g.FillRectangle(brush, 0, 0, 12, 12);
            Swatches[c.ToArgb()] = bitmap;
            return bitmap;
        }
    }

    /// <summary>Asks for a name and makes a profile. Its id, or null when cancelled or refused (said why).</summary>
    private string? AskNewProfile()
    {
        if (_session is null)
            return null;
        string? name = PromptBox.Ask(this, "New profile",
            "A name for the profile, Work or a second Gmail. Its tabs have their own sign-ins, cookies, site data and saved passwords.", "");
        if (name is null)
            return null;
        try
        {
            var made = _session.Profiles.Add(name);
            PushSettingsChanged();
            return made.Id;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Gergur", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
    }

    /// <summary>
    /// The profile rows of a menu: the default profile, each profile with its colour, and "New
    /// profile...". <paramref name="current"/> is checked and left out of what can be chosen
    /// (a tab's own profile); null when there is none.
    /// </summary>
    private List<ToolStripItem> ProfileItems(Action<string> choose, string? current)
    {
        var items = new List<ToolStripItem>();
        var defaultItem = new ToolStripMenuItem("Default", null, (_, _) => choose(""))
        {
            Checked = current == "",
            Enabled = current != "",
        };
        items.Add(defaultItem);
        foreach (var profile in _session?.Profiles.Items ?? [])
        {
            string id = profile.Id;
            var item = new ToolStripMenuItem(profile.Name.Replace("&", "&&"), Swatch(ProfileColorOf(id)), (_, _) => choose(id))
            {
                Checked = current == id,
                Enabled = current != id,
            };
            items.Add(item);
        }
        items.Add(new ToolStripSeparator());
        bool canAdd = _session is { Profiles: { Unreadable: false } store } && store.Items.Count < ProfileStore.MaxProfiles;
        items.Add(new ToolStripMenuItem("New profile...", null, (_, _) =>
        {
            if (AskNewProfile() is { } id)
                choose(id);
        }) { Enabled = canAdd });
        return items;
    }

    /// <summary>The main menu's "New tab in profile" list.</summary>
    private ToolStripMenuItem BuildProfilesMenu()
    {
        var menu = new ToolStripMenuItem("New tab in profile");
        menu.DropDownItems.AddRange(ProfileItems(NewTabInProfile, null).ToArray());
        menu.DropDownItems.Add(new ToolStripMenuItem("Manage profiles", null, (_, _) => OpenSettings()));
        return menu;
    }

    /// <summary>The detail beside "New tab in profile" in the main menu: how many profiles there are.</summary>
    private string? ProfilesMenuDetail()
        => _session is { Profiles.Items.Count: > 0 and var count } ? count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) : null;

    /// <summary>
    /// The + button's right-click, and the profile button: a new tab in any profile. From the
    /// button it hangs under it (<paramref name="button"/>, on screen), otherwise at the point.
    /// </summary>
    private void ShowNewTabMenu(Point screen, Rectangle? button = null)
    {
        var menu = NewContextMenu();
        menu.Items.Add(new ToolStripMenuItem("New tab in profile") { Enabled = false });
        menu.Items.AddRange(ProfileItems(NewTabInProfile, null).ToArray());
        menu.Items.Add(new ToolStripMenuItem("Manage profiles", null, (_, _) => OpenSettings()));
        ShowOnOwnScreen(menu, screen, button);
    }

    /// <summary>A tab's right-click: a new tab beside it in its profile, its page in another profile, close.</summary>
    private void ShowTabMenu(Tab tab, Point screen)
    {
        if (Tabs is null || !Tabs.Tabs.Contains(tab))
            return;
        var menu = NewContextMenu();
        string profile = tab.Profile;
        menu.Items.Add(new ToolStripMenuItem($"New tab in {ProfileNameOf(profile).Replace("&", "&&")}", null, (_, _) => NewTabInProfile(profile)));
        var reopen = new ToolStripMenuItem("Open this page in profile")
        {
            // The browser's own pages are not anybody's sign-in; they stay where they are.
            Enabled = tab.ShownPage is null && !HomePage.IsHome(tab.Url),
        };
        reopen.DropDownItems.AddRange(ProfileItems(id => _ = ReopenInProfileAsync(tab, id), profile).ToArray());
        menu.Items.Add(reopen);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Close tab", null, (_, _) => _ = CloseTabAsync(tab)));
        ShowOnOwnScreen(menu, screen, null);
    }

    /// <summary>
    /// Shows a menu where it is wholly on one monitor. Left to itself, WinForms slides a menu
    /// that does not fit beside its point onto the next monitor along: the profile button's
    /// menu opened on the person's other monitor.
    /// </summary>
    private static void ShowOnOwnScreen(ContextMenuStrip menu, Point screen, Rectangle? button)
    {
        var size = menu.GetPreferredSize(Size.Empty);
        var at = button is { } b
            ? MenuPlacement.For(b, size, Screen.FromRectangle(b).WorkingArea)
            : MenuPlacement.AtPoint(screen, size, Screen.FromPoint(screen).WorkingArea);
        menu.Show(at);
    }

    private ContextMenuStrip NewContextMenu()
    {
        var menu = new ContextMenuStrip { Renderer = new ChromeRenderer(), ShowImageMargin = true, ShowCheckMargin = true };
        // A click on the page, which this app's menus never see, closes it too.
        MenuDismiss.Attach(menu);
        // One per opening: disposed once it has closed and its click has run. The swatches are
        // shared (Swatch), so they are let go of first, never disposed with it.
        menu.Closed += (_, _) => BeginInvoke(() =>
        {
            foreach (var item in AllItems(menu.Items).ToList())
                item.Image = null;
            menu.Dispose();
        });
        return menu;
    }

    private static IEnumerable<ToolStripItem> AllItems(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            yield return item;
            if (item is ToolStripMenuItem { HasDropDownItems: true } parent)
                foreach (var inner in AllItems(parent.DropDownItems))
                    yield return inner;
        }
    }

    /// <summary>How many tabs, in every window, are in a profile. UI thread.</summary>
    internal static int TabsInProfile(AppSession session, string profile)
        => session.Windows.Sum(w => w.Tabs?.AllTabs.Count(t => t.Profile == profile) ?? 0);

    /// <summary>Closes every tab in a profile, in every window, for its deletion. UI thread.</summary>
    internal static async Task CloseTabsInProfileAsync(AppSession session, string profile)
    {
        if (profile.Length == 0)
            return;
        foreach (var window in session.Windows.ToList())
        {
            if (window.IsDisposed || window.Tabs is not { } manager)
                continue;
            foreach (var tab in manager.AllTabs.Where(t => t.Profile == profile).ToList())
            {
                try
                {
                    await manager.CloseTabAsync(tab);
                }
                catch (Exception ex)
                {
                    DebugLog.WriteAlways($"a tab of a deleted profile could not be closed: {ex.Message}");
                }
            }
        }
    }
}
