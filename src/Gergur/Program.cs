using System.Diagnostics;
using System.Runtime.InteropServices;
using Gergur.App;
using Gergur.UI;

namespace Gergur;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_RESTORE = 9;

    [STAThread]
    private static void Main(string[] args)
    {
        var argList = args.ToList();
        // Settings that require new engine flags restart via "exe --wait-restart <oldPid>":
        // wait for the old instance AND its engine to die, or the flags silently no-op.
        int waitIndex = argList.IndexOf("--wait-restart");
        if (waitIndex >= 0 && waitIndex + 1 < argList.Count && int.TryParse(argList[waitIndex + 1], out int oldPid))
        {
            argList.RemoveRange(waitIndex, 2);
            try { Process.GetProcessById(oldPid).WaitForExit(15000); } catch { }
            Thread.Sleep(3000); // grace for the shared browser process to exit
        }

        using var mutex = new Mutex(initiallyOwned: true, @"Local\Gergur.SingleInstance" + Settings.InstanceSuffix, out bool isFirstInstance);
        // "Gergur.exe --quit" quits the running one the way a restart should: every window saved
        // once, then closed. Exit code 0 when it was handed over (the quit itself follows), 1 when
        // none is running or it could not be told, so a script can tell.
        if (argList.Contains(SingleInstance.QuitMessage))
        {
            if (isFirstInstance || !SingleInstance.ForwardUrl(SingleInstance.QuitMessage))
                Environment.ExitCode = 1;
            return;
        }
        if (!isFirstInstance)
        {
            // Already running. As the default browser this is the common case: Windows
            // runs "Gergur.exe <url>" for every link click and sign-in page, so hand the
            // url over rather than dropping it. Nothing to forward, or nobody home:
            // surface the running window instead.
            string? url = argList.FirstOrDefault(a => !a.StartsWith('-'));
            if (url is null || !SingleInstance.ForwardUrl(url))
                FocusRunningInstance();
            return;
        }

        ApplicationConfiguration.Initialize();
#pragma warning disable WFO5001 // SetColorMode is marked experimental
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001

        // Tearing a tab off makes a second window, so the loop cannot be tied to the
        // first form: it runs until the last window closes.
        var context = new ApplicationContext();
        MainForm.LastWindowClosed += (_, _) => context.ExitThread();
        new MainForm(argList.FirstOrDefault(a => !a.StartsWith('-'))).Show();
        SingleInstance.StartListener(MainForm.OnInstanceMessage);
        Application.Run(context);
        App.AppSession.Current?.StopSongCatalog();
    }

    private static void FocusRunningInstance()
    {
        try
        {
            var other = Process.GetProcessesByName("Gergur")
                .FirstOrDefault(p => p.Id != Environment.ProcessId && p.MainWindowHandle != IntPtr.Zero);
            if (other is not null)
            {
                ShowWindow(other.MainWindowHandle, SW_RESTORE);
                SetForegroundWindow(other.MainWindowHandle);
            }
        }
        catch
        {
            // Focus stealing is best-effort; never block exit on it.
        }
    }
}
