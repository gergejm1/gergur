using System.Runtime.InteropServices;

namespace Gergur.UI;

/// <summary>
/// Closes a context menu when the person clicks anywhere else, the page included. A
/// ToolStripDropDown closes by itself on a click in this app's own windows, but the page is
/// drawn by the engine's process, whose clicks it never sees: the profiles menu stayed open
/// over the page until something else was chosen (the person found it annoying). The panels
/// watch for the same reason (<see cref="FlyoutPanel"/>).
/// </summary>
internal static class MenuDismiss
{
    /// <summary>How often the mouse is looked at while the menu is up.</summary>
    internal const int WatchMs = 40;

    /// <summary>
    /// Whether a menu goes now: a button went down since the last look (not the one held from
    /// the click that opened it) and the pointer is not over the menu or one of its submenus.
    /// </summary>
    internal static bool ShouldClose(bool wasDown, bool isDown, bool overMenu) => isDown && !wasDown && !overMenu;

    /// <summary>
    /// When a press last closed a menu. The button that opened it uses this: the press on it
    /// closes the menu, and its click on release must not open it straight back.
    /// </summary>
    internal static DateTime ClosedByPressAtUtc { get; private set; }

    /// <summary>Whether a click now is the release of the press that just closed a menu.</summary>
    internal static bool JustClosedByPress(DateTime nowUtc, DateTime closedAtUtc) => nowUtc - closedAtUtc < TimeSpan.FromMilliseconds(400);

    /// <summary>Watches <paramref name="menu"/> from when it opens until it closes.</summary>
    internal static void Attach(ToolStripDropDown menu)
    {
        var timer = new System.Windows.Forms.Timer { Interval = WatchMs };
        bool wasDown = false;
        timer.Tick += (_, _) =>
        {
            if (menu.IsDisposed || !menu.Visible)
            {
                timer.Stop();
                return;
            }
            bool isDown = AnyButtonDown();
            if (ShouldClose(wasDown, isDown, Over(menu, Cursor.Position)))
            {
                timer.Stop();
                // A timer tick has nothing above it to catch, and the app has no handler for
                // what escapes: a menu going away under the close is let be.
                try
                {
                    if (!menu.IsDisposed)
                        menu.Close(ToolStripDropDownCloseReason.AppClicked);
                }
                catch (ObjectDisposedException)
                {
                }
                ClosedByPressAtUtc = DateTime.UtcNow;
                return;
            }
            wasDown = isDown;
        };
        menu.Opened += (_, _) =>
        {
            wasDown = AnyButtonDown();   // the click that opened it is still held
            timer.Start();
        };
        menu.Closed += (_, _) => timer.Stop();
        menu.Disposed += (_, _) => timer.Dispose();
    }

    /// <summary>The point is on the menu or any submenu open from it.</summary>
    private static bool Over(ToolStripDropDown menu, Point screen)
    {
        if (menu.Visible && menu.Bounds.Contains(screen))
            return true;
        foreach (ToolStripItem item in menu.Items)
        {
            if (item is ToolStripDropDownItem { DropDown: { Visible: true } inner } && Over(inner, screen))
                return true;
        }
        return false;
    }

    // The held bit only: the pressed-since bit is shared by every caller and is FlyoutPanel's.
    private static bool AnyButtonDown()
        => (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 || (GetAsyncKeyState(0x04) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
