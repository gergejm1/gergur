using Gergur.Tabs;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// The engine's own download flyout showing instead of Gergur's downloads panel, which the
/// person saw "sometimes" (see CLAUDE.md, the bullet on the engine's download flyout): a
/// download held for a window to start listening, the flyout closed when it is a second list
/// of a download Gergur took over, left open otherwise, and every way a download is left to the
/// engine written to the log.
/// </summary>
public sealed class EngineDownloadFlyoutTests
{
    private static readonly DateTime Now = new(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Never = DateTime.MinValue;

    [Fact]
    public void TheFlyoutIsClosedJustAfterADownloadWasTakenOver()
    {
        Assert.True(Tab.ClosesEngineFlyout(open: true, Now.AddSeconds(-1), Never, Now));
        Assert.True(Tab.ClosesEngineFlyout(open: true, Now, Never, Now));
        // One left to the engine before ours does not count against it.
        Assert.True(Tab.ClosesEngineFlyout(open: true, Now.AddSeconds(-1), Now.AddSeconds(-5), Now));
    }

    [Fact]
    public void TheFlyoutIsLeftOpenWhenNoDownloadOfOursIsRecent()
    {
        // It may be the only thing saying a file is downloading.
        Assert.False(Tab.ClosesEngineFlyout(open: true, Never, Never, Now));
        Assert.False(Tab.ClosesEngineFlyout(open: true, Now - Tab.EngineFlyoutWindow, Never, Now));
        // A clock that went back is not "a moment ago".
        Assert.False(Tab.ClosesEngineFlyout(open: true, Now.AddMinutes(5), Never, Now));
    }

    [Fact]
    public void TheFlyoutIsLeftOpenWhenADownloadWasLeftToTheEngineSinceOurs()
    {
        // Ours, then one the engine kept (nothing listening, or our handler throwing): the
        // flyout is about that one, and the only thing showing it.
        Assert.False(Tab.ClosesEngineFlyout(open: true, Now.AddSeconds(-3), Now.AddSeconds(-1), Now));
        Assert.False(Tab.ClosesEngineFlyout(open: true, Now.AddSeconds(-1), Now.AddSeconds(-1), Now));
    }

    [Fact]
    public void AFlyoutClosingIsNeverClosedAgain()
        => Assert.False(Tab.ClosesEngineFlyout(open: false, Now, Never, Now));

    [Fact]
    public void TheFlyoutOfADownloadOfOursIsClosedAndSaidSo()
    {
        bool open = true;
        int closes = 0;
        string did = Tab.CloseEngineFlyoutIfOurs(() => open, Now.AddSeconds(-1), Never, Now, () => { closes++; open = false; });
        Assert.Equal(1, closes);
        Assert.Equal("a download of ours, closed", did);
    }

    [Fact]
    public void AFlyoutThatWouldNotCloseIsSaidSo()
    {
        int closes = 0;
        string did = Tab.CloseEngineFlyoutIfOurs(() => true, Now.AddSeconds(-1), Never, Now, () => closes++);
        Assert.Equal(1, closes);
        Assert.Equal("a download of ours, but it stayed open", did);
    }

    [Fact]
    public void AFlyoutOfNoDownloadOfOursIsNeverClosed()
    {
        int closes = 0;
        Assert.Equal("no download of ours, left open", Tab.CloseEngineFlyoutIfOurs(() => true, Never, Never, Now, () => closes++));
        Assert.Equal("no download of ours, left open", Tab.CloseEngineFlyoutIfOurs(() => true, Now.AddSeconds(-3), Now.AddSeconds(-1), Now, () => closes++));
        Assert.Equal(0, closes);
    }

    [Fact]
    public void AFlyoutAlreadyShutIsLeftAlone()
    {
        int closes = 0;
        Assert.Equal("shut again by itself", Tab.CloseEngineFlyoutIfOurs(() => false, Now, Never, Now, () => closes++));
        Assert.Equal(0, closes);
    }

    [Fact]
    public void ADownloadIsHeldLongerThanAWindowTakesToAdoptATab()
        => Assert.InRange(Tab.ListenerWait, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));

    // A clock moved only by the waits, so the tests take no time.
    private sealed class Clock
    {
        public DateTime At = Now;
        public int Waits;
        public Task Step() { Waits++; At = At.AddMilliseconds(100); return Task.CompletedTask; }
    }

    [Fact]
    public async Task AListenerAlreadyThereIsTakenWithoutWaiting()
    {
        var clock = new Clock();
        object listener = new();
        var found = await Tab.WaitForListenerAsync(() => listener, () => false, Tab.ListenerWait, clock.Step, () => clock.At);
        Assert.Same(listener, found);
        Assert.Equal(0, clock.Waits);
    }

    [Fact]
    public async Task AListenerThatComesWhileItWaitsIsTaken()
    {
        // A tab between windows: the new one wires it a few waits later.
        var clock = new Clock();
        object listener = new();
        var found = await Tab.WaitForListenerAsync(() => clock.Waits >= 7 ? listener : null, () => false, Tab.ListenerWait, clock.Step, () => clock.At);
        Assert.Same(listener, found);
        Assert.Equal(7, clock.Waits);
    }

    [Fact]
    public async Task NoListenerByTheEndOfTheWaitIsNone()
    {
        var clock = new Clock();
        var found = await Tab.WaitForListenerAsync<object>(() => null, () => false, TimeSpan.FromSeconds(2), clock.Step, () => clock.At);
        Assert.Null(found);
        Assert.Equal(20, clock.Waits);
    }

    [Fact]
    public async Task AViewGoneWhileItWaitsEndsTheWaitWithNone()
    {
        var clock = new Clock();
        object listener = new();
        // Gone after three waits, and a listener there by then: none all the same.
        var found = await Tab.WaitForListenerAsync(() => clock.Waits >= 3 ? listener : null, () => clock.Waits >= 3, Tab.ListenerWait, clock.Step, () => clock.At);
        Assert.Null(found);
        Assert.Equal(3, clock.Waits);
    }

    [Fact]
    public void TheFlyoutIsWatchedAndEveryDownloadLeftToTheEngineIsWritten()
    {
        // Wiring with no seam for a live view: pinned in the source.
        string tab = Source(Path.Combine("Tabs", "Tab.cs"));
        Assert.Contains("core.IsDefaultDownloadDialogOpenChanged += OnDefaultDownloadDialogOpenChanged;", tab);
        Assert.Contains("deferral = e.GetDeferral();", tab);
        Assert.Contains("download left to the engine ({Id}): nothing was listening", tab);
        Assert.Contains("download left to the engine ({Id}): {ex.GetType().Name}", tab);
        Assert.Contains("a new window was left to the engine ({Id}): no view for it", tab);
        string form = Source(Path.Combine("UI", "MainForm.cs"));
        // The window's listener itself, from its first line to the next handler wired.
        int from = form.IndexOf("tab.DownloadStarted += (source, operation) =>", StringComparison.Ordinal);
        int to = form.IndexOf("tab.FindStatusChanged +=", from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string listener = form[from..to];
        int notReady = listener.IndexOf("a download started before the window was ready ({tab.Id}): left to the engine", StringComparison.Ordinal);
        Assert.True(notReady >= 0);
        // Refused right there, before anything is listed.
        int refused = listener.IndexOf("return false;", notReady, StringComparison.Ordinal);
        Assert.True(refused > notReady && refused < listener.IndexOf("_session.Downloads.Track(operation)", StringComparison.Ordinal));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(listener, "return false;"));
        Assert.EndsWith("return true;\n        };", listener.Replace("\r\n", "\n").TrimEnd());
        // The listener's answer decides: refused, the engine keeps the download.
        Assert.Contains("if (!listener(this, e.DownloadOperation))", tab);
        Assert.Contains("deferral?.Complete();", tab);
        // No address in any of them: the log is kept.
        foreach (var line in (tab + form).Split('\n').Where(l => l.Contains("left to the engine") || l.Contains("download flyout") || l.Contains("before the window was ready")))
            Assert.DoesNotContain("Url", line);
    }

    private static string Source(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Gergur.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Gergur.slnx not found"), "src", "Gergur", relative));
    }
}
