using System.Text.Json;
using Gergur.App;
using Gergur.Data;
using Gergur.Tabs;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// Browser profiles (Data/ProfileStore.cs): a tab in one has its own sign-ins, so the same site
/// can be two accounts at once. The store, a tab keeping its profile through a session and a
/// reopen, and the wiring that builds a view in it. See "Profiles" in CLAUDE.md.
/// </summary>
public sealed class ProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gergur-tests", "profiles-" + Guid.NewGuid().ToString("N"));

    public ProfileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string FilePath => Path.Combine(_dir, "profiles.json");

    private static string Code(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Gergur.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine([dir!.FullName, "src", "Gergur", .. parts]));
    }

    // ------------------------------------------------------------------ the store

    [Fact]
    public void AProfileIsMadeNamedColouredAndKept()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("  Work  ");
        var second = store.Add("Second Gmail");

        Assert.Equal("Work", work.Name);
        Assert.True(ProfileStore.IsId(work.Id));
        Assert.NotEqual(work.Id, second.Id);
        // Two side by side are told apart: each takes the first colour nobody has.
        Assert.Equal(ProfileStore.Palette[0], work.Color);
        Assert.Equal(ProfileStore.Palette[1], second.Color);

        var again = new ProfileStore(FilePath);
        Assert.Equal(["Work", "Second Gmail"], again.Items.Select(p => p.Name));
        Assert.Equal(work, again.Find(work.Id));
        Assert.False(again.Unreadable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200b\u0007")]
    [InlineData("default")]
    [InlineData("WORK")]
    public void ANameThatIsEmptyTheDefaultsOrTakenIsRefused(string name)
    {
        var store = new ProfileStore(FilePath);
        store.Add("Work");
        Assert.Throws<ArgumentException>(() => store.Add(name));
        Assert.Single(store.Items);
    }

    [Fact]
    public void ANameIsOneLineAndShort()
    {
        Assert.Equal("Work", ProfileStore.CleanName("Wo\nrk"));
        Assert.Equal(ProfileStore.MaxName, ProfileStore.CleanName(new string('a', 100)).Length);
    }

    [Fact]
    public void RenamingAndRecolouringKeepTheIdSoTheDataStays()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        store.Add("Home");
        store.Rename(work.Id, "Office");
        store.Recolor(work.Id, "#9334e6");
        var after = new ProfileStore(FilePath).Find(work.Id)!;
        Assert.Equal("Office", after.Name);
        Assert.Equal("#9334E6", after.Color);
        Assert.Throws<ArgumentException>(() => store.Rename(work.Id, "home"));
        Assert.Throws<ArgumentException>(() => store.Recolor(work.Id, "red; background:url(x)"));
        Assert.Throws<ArgumentException>(() => store.Rename("p-ffffffff", "Nobody"));
        // Its own name in another case is no clash with itself.
        store.Rename(work.Id, "OFFICE");
        Assert.Equal("OFFICE", store.Find(work.Id)!.Name);
    }

    [Fact]
    public void ADeletedProfilesDataGoesAtTheNextStartAndNotBefore()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        var home = store.Add("Home");
        string engine = Path.Combine(_dir, "Profile");
        string workData = ProfileStore.DataFolderOf(engine, work.Id);
        string homeData = ProfileStore.DataFolderOf(engine, home.Id);
        Directory.CreateDirectory(workData);
        Directory.CreateDirectory(homeData);
        File.WriteAllText(Path.Combine(workData, "Cookies"), "x");

        store.Delete(work.Id);
        Assert.Null(store.Find(work.Id));
        Assert.True(Directory.Exists(workData), "the engine has it open now");
        Assert.Equal([work.Id], new ProfileStore(FilePath).Deleted);
        // A tab of it coming back goes to the default profile.
        Assert.Equal("", store.Resolve(work.Id));
        Assert.Equal(home.Id, store.Resolve(home.Id));

        var next = new ProfileStore(FilePath);
        next.RemoveDeletedData(engine);
        Assert.False(Directory.Exists(workData));
        Assert.True(Directory.Exists(homeData), "only the deleted one");
        Assert.Empty(new ProfileStore(FilePath).Deleted);
        // Its id is never taken again, so a new profile cannot land on data still to be cleared.
        var later = new ProfileStore(FilePath);
        later.Delete(home.Id);
        var ids2 = new Queue<string>([home.Id, "p-0000cafe"]);
        Assert.Equal("p-0000cafe", later.Add("Again", ids2.Dequeue).Id);
    }

    // ------------------------------------------------------------------ bookmarks per profile

    [Fact]
    public void EachProfileHasItsOwnBookmarksInItsOwnFile()
    {
        var books = new ProfileBookmarks(_dir);
        books.For("").Toggle("https://example.com/", "Default's");
        books.For("p-0123abcd").Toggle("https://work.example/", "Work's");

        // The person asked for a profile's bookmarks to be completely different.
        Assert.Equal(["Default's"], books.For("").Items.Select(b => b.Title));
        Assert.Equal(["Work's"], books.For("p-0123abcd").Items.Select(b => b.Title));
        Assert.Empty(books.For("p-0000beef").Items);
        Assert.False(books.For("p-0123abcd").Contains("https://example.com/"));
        // The default profile keeps the file bookmarks always were in.
        Assert.True(File.Exists(Path.Combine(_dir, "bookmarks.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "bookmarks-p-0123abcd.json")));
        Assert.Same(books.For("p-0123abcd"), books.For("p-0123abcd"));

        var again = new ProfileBookmarks(_dir);
        Assert.Equal(["Work's"], again.For("p-0123abcd").Items.Select(b => b.Title));
        Assert.Equal(["Default's"], again.For(null).Items.Select(b => b.Title));
    }

    [Fact]
    public void AChangeToAnyProfilesBookmarksIsSaidWithItsStore()
    {
        var books = new ProfileBookmarks(_dir);
        var work = books.For("p-0123abcd");
        object? changed = null;
        books.Changed += (sender, _) => changed = sender;
        work.Toggle("https://work.example/", "Work's");
        Assert.Same(work, changed);
    }

    [Theory]
    [InlineData("..\\x")]
    [InlineData("Default")]
    [InlineData("p-0123ABCD")]
    public void ANameThatIsNotAProfileIdIsTheDefaultsBookmarks(string profile)
    {
        Assert.Equal(Path.Combine(_dir, "bookmarks.json"), ProfileBookmarks.PathFor(_dir, profile));
        var books = new ProfileBookmarks(_dir);
        Assert.Same(books.For(""), books.For(profile));
    }

    [Fact]
    public void AProfilesUnreadableBookmarksAreNamedAsItsOwnFile()
    {
        string path = ProfileBookmarks.PathFor(_dir, "p-0123abcd");
        File.WriteAllText(path, "{ damaged");
        File.WriteAllText(Path.Combine(_dir, "bookmarks.json"), "[]");
        var books = new ProfileBookmarks(_dir);

        var work = books.For("p-0123abcd");
        Assert.True(work.Unreadable);
        Assert.Equal("bookmarks-p-0123abcd.json", work.FileName);
        var refused = Assert.Throws<BookmarkStore.UnreadableException>(() => work.Toggle("https://x.example/", "X"));
        // Naming the default's file would have the person rename the healthy one.
        Assert.Equal("bookmarks-p-0123abcd.json", refused.FileName);
        Assert.Contains("bookmarks-p-0123abcd.json could not be read", refused.Message);
        Assert.Contains("rename bookmarks-p-0123abcd.json", refused.Message);
        Assert.DoesNotContain("bookmarks.json", refused.Message);
        Assert.Equal("{ damaged", File.ReadAllText(path));
        // The default's list is untouched by it.
        Assert.False(books.For("").Unreadable);
        books.For("").Toggle("https://example.com/", "Fine");
    }

    [Fact]
    public void ADeletedProfilesBookmarksThatCannotGoYetAreTriedAgain()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        string path = ProfileBookmarks.PathFor(_dir, work.Id);
        File.WriteAllText(path, "[]");
        store.Delete(work.Id);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            new ProfileStore(FilePath).RemoveDeletedData(Path.Combine(_dir, "Profile"), _dir);
        Assert.True(File.Exists(path));
        Assert.Equal([work.Id], new ProfileStore(FilePath).Deleted);

        new ProfileStore(FilePath).RemoveDeletedData(Path.Combine(_dir, "Profile"), _dir);
        Assert.False(File.Exists(path));
        Assert.Empty(new ProfileStore(FilePath).Deleted);
    }

    [Fact]
    public void ADeletedProfilesBookmarksGoWithItsDataAtTheNextStart()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        var home = store.Add("Home");
        var books = new ProfileBookmarks(_dir);
        books.For("").Toggle("https://example.com/", "Default's");
        books.For(work.Id).Toggle("https://work.example/", "Work's");
        books.For(home.Id).Toggle("https://home.example/", "Home's");

        store.Delete(work.Id);
        new ProfileStore(FilePath).RemoveDeletedData(Path.Combine(_dir, "Profile"), _dir);

        Assert.False(File.Exists(ProfileBookmarks.PathFor(_dir, work.Id)));
        Assert.True(File.Exists(ProfileBookmarks.PathFor(_dir, home.Id)), "only the deleted one");
        Assert.True(File.Exists(Path.Combine(_dir, "bookmarks.json")), "never the default's");
    }

    [Fact]
    public void TheWindowShowsTheBookmarksOfTheProfileInFront_SourceCheck()
    {
        string form = Code("UI", "MainForm.cs");
        string profiles = Code("UI", "MainForm.Profiles.cs");
        // The bar, the star, the menu and the own pages all go through a profile's list.
        Assert.DoesNotContain("_session.Bookmarks.Items", form);
        Assert.Contains("_session.Bookmarks.For(tab.Profile)", form);
        Assert.Contains("_session?.Bookmarks.For(active.Profile).Contains(active.Url)", form);
        Assert.Contains("_session.Bookmarks.For(active.Profile).Toggle(active.Url, active.Title)", form);
        Assert.Contains("CreateTabAsync(url, activate: false, profile: tab.Profile)", form);
        // First thing whenever the chrome follows the tab in front.
        Assert.Matches(@"private void UpdateProfileChrome\(Tab\? active\)\s*\{\s*SyncBookmarksBar\(\);", profiles);
        Assert.Contains("RemoveDeletedData(BrowserEnvironment.UserDataFolder, Settings.DataDir)", Code("App", "AppSession.cs"));
    }

    [Fact]
    public void OnlyGergursOwnIdsAreEverAFolderOrAProfileName()
    {
        Assert.True(ProfileStore.IsId("p-0123abcd"));
        foreach (var bad in new[] { "", "Default", "p-0123ABCD", "p-0123abc", "p-0123abcde", "..\\x", "p-0123abc/", null })
            Assert.False(ProfileStore.IsId(bad));
        File.WriteAllText(FilePath, """{ "Profiles": [], "Deleted": ["..\\..\\Windows"] }""");
        var store = new ProfileStore(FilePath);
        Assert.True(store.Unreadable);
    }

    [Fact]
    public void AnUnreadableListIsNeverWrittenOverAndKeepsItsTabsWhereTheyWere()
    {
        File.WriteAllText(FilePath, "{ damaged");
        var store = new ProfileStore(FilePath);
        Assert.True(store.Unreadable);
        Assert.Throws<IOException>(() => store.Add("Work"));
        Assert.Equal("{ damaged", File.ReadAllText(FilePath));
        // Its data is still there: a tab of it stays in it rather than the next save forgetting which.
        Assert.Equal("p-0123abcd", store.Resolve("p-0123abcd"));
        Assert.Equal("", store.Resolve("not an id"));
        // And the start clears nothing.
        store.RemoveDeletedData(Path.Combine(_dir, "Profile"));
        Assert.Equal("{ damaged", File.ReadAllText(FilePath));
    }

    [Fact]
    public void AnAgentNamesAProfileByItsNameInAnyCase()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        Assert.Equal(work.Id, AgentServer.ProfileIdFor(store, "work"));
        Assert.Equal(work.Id, AgentServer.ProfileIdFor(store, " WORK "));
        Assert.Equal("", AgentServer.ProfileIdFor(store, "Default"));
        Assert.Equal("", AgentServer.ProfileIdFor(store, ""));
        Assert.Null(AgentServer.ProfileIdFor(store, "Home"));
        // The refusal names nothing of the person's.
        string server = Code("App", "AgentServer.cs");
        Assert.Contains("Json(new { error = \"there is no profile with that name\" })", server);
    }

    [Fact]
    public void ATabMovedToAnotherProfileIsClosedOnlyOnceTheNewOneHasItsPage()
    {
        Assert.True(MainForm.ShouldCloseAfterReopen(openedHasView: true, openedCouldNotStart: false));
        Assert.False(MainForm.ShouldCloseAfterReopen(openedHasView: false, openedCouldNotStart: false));
        Assert.False(MainForm.ShouldCloseAfterReopen(openedHasView: false, openedCouldNotStart: true));
        Assert.Contains("if (ShouldCloseAfterReopen(opened.HasView, opened.CouldNotStart) && manager.Tabs.Contains(tab))", Code("UI", "MainForm.Profiles.cs"));
    }

    [Fact]
    public async Task AClosedTabReopensInItsProfile()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        var manager = new TabManager(null!, new Control(), null!) { ResolveProfile = store.Resolve };
        manager.AddSnapshotTab(new TabSnapshot("https://a.example/", "A"));
        var closing = manager.AddSnapshotTab(new TabSnapshot("https://b.example/", "B", work.Id));
        await manager.CloseTabAsync(closing);
        Assert.Equal(1, manager.RecentlyClosedCount);
        await manager.ReopenClosedAsync();
        var back = Assert.Single(manager.Tabs, t => t.Url == "https://b.example/");
        Assert.Equal(work.Id, back.Profile);
    }

    [Fact]
    public void AMenuClosesOnAClickElsewhereButNotOnTheClickThatOpenedIt()
    {
        // A press that starts away from it: closed.
        Assert.True(MenuDismiss.ShouldClose(wasDown: false, isDown: true, overMenu: false));
        // The right button still held from opening it, or a press on the menu itself: kept.
        Assert.False(MenuDismiss.ShouldClose(wasDown: true, isDown: true, overMenu: false));
        Assert.False(MenuDismiss.ShouldClose(wasDown: false, isDown: true, overMenu: true));
        Assert.False(MenuDismiss.ShouldClose(wasDown: false, isDown: false, overMenu: false));
        Assert.Contains("MenuDismiss.Attach(menu);", Code("UI", "MainForm.Profiles.cs"));
        // The profile button's own click, releasing the press that closed its menu, does not reopen it.
        var closed = new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(MenuDismiss.JustClosedByPress(closed.AddMilliseconds(150), closed));
        Assert.False(MenuDismiss.JustClosedByPress(closed.AddSeconds(2), closed));
    }

    [Fact]
    public void AProfilesColourTintsTheChromeAndStaysDark()
    {
        Assert.Equal(Color.FromArgb(10, 20, 30), MainForm.Blend(Color.FromArgb(10, 20, 30), Color.White, 0f));
        Assert.Equal(Color.White.ToArgb(), MainForm.Blend(Color.FromArgb(10, 20, 30), Color.White, 1f).ToArgb());
        // The brightest colour a profile can have still leaves the toolbar dark under light text.
        var tinted = MainForm.Blend(Theme.ToolbarBg, Color.FromArgb(255, 255, 0), MainForm.ToolbarTint);
        Assert.True(tinted.GetBrightness() < 0.4f, $"{tinted}");
        Assert.True(MainForm.Blend(Theme.TabStripBg, Color.FromArgb(255, 255, 255), MainForm.StripTint).GetBrightness() < 0.3f);
    }

    [Fact]
    public void ThereIsALimit()
    {
        var store = new ProfileStore(FilePath);
        for (int i = 0; i < ProfileStore.MaxProfiles; i++)
            store.Add("P" + i);
        Assert.Throws<ArgumentException>(() => store.Add("One more"));
    }

    // ------------------------------------------------------------------ tabs keep their profile

    [Fact]
    public void TheSessionKeepsEachTabsProfileAndAnOldFileIsAllDefault()
    {
        var manager = new TabManager(null!, new Control(), null!);
        manager.AddSnapshotTab(new TabSnapshot("https://mail.example/", "Mail", "p-0123abcd"));
        manager.AddSnapshotTab(new TabSnapshot("https://mail.example/", "Mail"));

        var window = Assert.Single(AppSession.SessionOf([(false, manager.Tabs, null)])!);
        Assert.Equal(["p-0123abcd", null], window.Tabs.Select(t => t.Profile));

        string path = Path.Combine(_dir, "session.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { Windows = new[] { window } }));
        var back = Assert.Single(SessionStore.LoadFrom(path));
        Assert.Equal(["p-0123abcd", null], back.Tabs.Select(t => t.Profile));

        File.WriteAllText(path, """{ "Windows": [ { "Tabs": [ { "Url": "https://a.example/", "Title": "A" } ], "ActiveIndex": 0 } ] }""");
        Assert.Null(Assert.Single(Assert.Single(SessionStore.LoadFrom(path)).Tabs).Profile);
    }

    [Fact]
    public void ATabComingBackIsPutWhereTheStoreSaysAndClosingRemembersItsProfile_SourceCheckForThePush()
    {
        var store = new ProfileStore(FilePath);
        var work = store.Add("Work");
        var manager = new TabManager(null!, new Control(), null!) { ResolveProfile = store.Resolve };
        var kept = manager.AddSnapshotTab(new TabSnapshot("https://a.example/", "A", work.Id));
        var gone = manager.AddSnapshotTab(new TabSnapshot("https://b.example/", "B", "p-0000dead"));
        Assert.Equal(work.Id, kept.Profile);
        Assert.Equal("", gone.Profile);

        string tabManager = Code("Tabs", "TabManager.cs");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(tabManager, @"_recentlyClosed\.Push\(new TabSnapshot\(tab\.Url, tab\.Title, tab\.Profile\)\);").Count);
    }

    [Fact]
    public void APopupIsInItsOpenersProfileAndAViewIsBuiltInItsTabs_SourceCheck()
    {
        string tabManager = Code("Tabs", "TabManager.cs");
        Assert.Contains("var tab = await CreateTabAsync(url: null, activate: true, profile: opener?.Profile ?? \"\");", tabManager);
        string environment = Code("App", "BrowserEnvironment.cs");
        // The default profile is built exactly as before; another through the controller options.
        Assert.Matches(@"if \(profile\.Length == 0\)\s*\{\s*await webView\.EnsureCoreWebView2Async\(Core\);\s*\}\s*else\s*\{\s*var options = Core\.CreateCoreWebView2ControllerOptions\(\);\s*options\.ProfileName = profile;\s*await webView\.EnsureCoreWebView2Async\(Core, options\);", environment);
        Assert.Contains("if (profile.Length > 0 && !Data.ProfileStore.IsId(profile))", environment);
    }

    [Fact]
    public void GoogleAccountsAreLearnedAndUsedInTheDefaultProfileOnly_SourceCheck()
    {
        string form = Code("UI", "MainForm.cs");
        int learned = form.IndexOf("tab.GoogleAccountChosen += (_, choice) =>", StringComparison.Ordinal);
        int gate = form.IndexOf("if (tab.Profile.Length != 0)", learned, StringComparison.Ordinal);
        int remember = form.IndexOf("_session.GoogleAccounts.Remember(site, choice.Email, DateTime.UtcNow)", learned, StringComparison.Ordinal);
        Assert.True(learned > 0 && gate > learned && gate < remember);
        string server = Code("App", "AgentServer.cs");
        Assert.Contains("=> tab.Profile.Length == 0 ? _session.GoogleAccounts.For(site) : null;", server);
        Assert.DoesNotContain("_session.GoogleAccounts.For(pageSite)", server);
        // The helper, and the check in RememberNamedAsync, which only a default-profile tab reaches.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(server, @"_session\.GoogleAccounts\.For\(").Count);
    }

    [Fact]
    public void UBlockLiteIsLoadedIntoEachProfile_SourceCheck()
    {
        string code = Code("Blocking", "UBlockLite.cs");
        Assert.Contains("private static readonly Dictionary<string, Task> _loading = new(StringComparer.OrdinalIgnoreCase);", code);
        Assert.Contains("_loadedIn.Add(profileName);", code);
        Assert.Contains("if (done.Contains(tab.Profile))", Code("App", "AppSession.cs"));
    }
}
