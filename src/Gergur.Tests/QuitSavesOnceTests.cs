using Gergur.App;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// A restart closed the windows one at a time and each close saved the ones still open, so the
/// last window to close was the session and a restart came back with one window of several
/// (2026-11-16, and the in-app Restart now did the same). The app going as a whole now saves
/// every window once, as it begins, and nothing after. The rule is <see cref="QuitGate"/>, counted
/// here with a stand-in save; the real one writes the real session file and is never called.
/// </summary>
public class QuitSavesOnceTests
{
    [Fact]
    public void AWindowsOwnSaveIsMadeUntilTheAppQuits()
    {
        int saves = 0;
        var gate = new QuitGate(() => saves++);
        gate.Save();
        gate.Save();
        Assert.Equal(2, saves);
        Assert.False(gate.Quitting);
    }

    [Fact]
    public void AQuitSavesOnceAndTheWindowsClosingAfterItSaveNothing()
    {
        int saves = 0;
        var gate = new QuitGate(() => saves++);
        gate.BeginQuit();
        Assert.Equal(1, saves);
        Assert.True(gate.Quitting);
        gate.BeginQuit();
        gate.Save();
        gate.Save();
        Assert.Equal(1, saves);
    }

    [Fact]
    public void QuitAllSavesBeforeClosingAnythingAndClosesEveryWindow()
    {
        var log = new List<string>();
        var gate = new QuitGate(() => log.Add("save"));
        var open = new HashSet<string> { "a", "b", "c" };
        gate.QuitAll(["a", "b", "c"],
            close: w => { log.Add("close " + w); gate.Save(); open.Remove(w); },
            stillOpen: open.Contains,
            failed: ex => throw ex);
        Assert.Equal(["save", "close a", "close b", "close c"], log);
        Assert.True(gate.Quitting);
    }

    [Fact]
    public void AWindowThatWillNotCloseLeavesTheOthersClosedAndSavingOnAgain()
    {
        int saves = 0;
        var failures = new List<Exception>();
        var gate = new QuitGate(() => saves++);
        var open = new HashSet<string> { "a", "b", "c" };
        gate.QuitAll(["a", "b", "c"],
            close: w =>
            {
                if (w == "b")
                    throw new InvalidOperationException("would not close");
                open.Remove(w);
            },
            stillOpen: open.Contains,
            failed: failures.Add);
        Assert.Equal(["b"], open);
        Assert.Single(failures);
        // The app runs on with b open, so its later saves count again.
        Assert.False(gate.Quitting);
        gate.Save();
        Assert.Equal(2, saves);
    }

    [Theory]
    [InlineData(CloseReason.ApplicationExitCall, true)]
    [InlineData(CloseReason.WindowsShutDown, true)]
    [InlineData(CloseReason.UserClosing, false)]
    [InlineData(CloseReason.TaskManagerClosing, false)]
    [InlineData(CloseReason.None, false)]
    [InlineData(CloseReason.FormOwnerClosing, false)]
    public void OnlyTheWholeAppGoingCountsAsQuitting(CloseReason reason, bool quits)
        => Assert.Equal(quits, MainForm.QuitsTheApp(reason));

    [Fact]
    public void OnlyTheQuitMessageQuits()
    {
        Assert.True(SingleInstance.IsQuit("--quit"));
        Assert.False(SingleInstance.IsQuit("https://example.com/--quit"));
        Assert.False(SingleInstance.IsQuit(" --quit"));
        Assert.False(SingleInstance.IsQuit(""));
    }

    [Fact]
    public void EveryWholeAppQuitGoesThroughTheGate()
    {
        string session = Source("App", "AppSession.cs"), form = Source("UI", "MainForm.cs"), program = Source("Program.cs");
        Assert.Contains("public void SaveSession() => Gate.Save();", session);
        Assert.Contains("public void BeginQuit() => Gate.BeginQuit();", session);
        Assert.Matches(@"public void QuitAll\(\)\s*\{\s*MainForm\[\] windows;\s*lock \(_windowsLock\)", session);
        // A window closing because the app goes begins the quit before its own save.
        Assert.Matches(@"if \(QuitsTheApp\(e\.CloseReason\)\)\s*_session\?\.BeginQuit\(\);\s*(//[^\n]*\n\s*)*_session\?\.SaveSession\(\);", form);
        // Restart now, the engine's own restart and --quit all go through it.
        Assert.Matches(@"private void RestartForNewEngineFlags\(\)[\s\S]*?session\.QuitAll\(\);", form);
        Assert.Matches(@"_closing = true;\s*_session\?\.BeginQuit\(\);\s*Application\.Restart\(\);", form);
        Assert.Contains("AppSession.Current?.WindowInUse() is not { } window", form);
        Assert.DoesNotContain("foreach (var window in _session?.Windows.ToList() ?? [this])", form);
        // --quit is looked at before a url is forwarded, says whether it was handed over, and
        // the listener tells the two apart.
        Assert.True(program.IndexOf("argList.Contains(SingleInstance.QuitMessage)", StringComparison.Ordinal)
            < program.IndexOf("SingleInstance.ForwardUrl(url)", StringComparison.Ordinal));
        Assert.Contains("if (isFirstInstance || !SingleInstance.ForwardUrl(SingleInstance.QuitMessage))\n                Environment.ExitCode = 1;", program);
        Assert.Contains("SingleInstance.StartListener(MainForm.OnInstanceMessage);", program);
    }

    private static string Source(params string[] parts)
        => File.ReadAllText(Path.Combine([Root(), "src", "Gergur", .. parts])).Replace("\r\n", "\n");

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
