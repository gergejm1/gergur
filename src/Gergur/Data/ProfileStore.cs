using System.Text.Json;
using System.Text.RegularExpressions;
using Gergur.App;
using Gergur.Diagnostics;

namespace Gergur.Data;

/// <summary>
/// A browser profile a tab can be in: its own cookies, site data, cache and saved passwords,
/// so the same site can be signed in to as two accounts at once. <paramref name="Id"/> is the
/// engine's profile name and never changes (renaming would otherwise move the data);
/// <paramref name="Name"/> is what the person calls it, and <paramref name="Color"/> marks
/// its tabs on the strip.
/// </summary>
public sealed record BrowserProfile(string Id, string Name, string Color);

/// <summary>
/// The profiles besides the default one, kept in <c>profiles.json</c> in the data folder.
/// The default profile is never listed: a tab in it has the empty id, the engine's own
/// profile, which is where everything was before profiles existed.
///
/// A deleted profile's data cannot be removed while the engine has it open, so deleting one
/// takes it off the list and records its id; its folder is removed at the next start, before
/// the engine is created (<see cref="RemoveDeletedData"/>). Held to the same rule as the
/// bookmarks: a file that is there and cannot be read is never written over.
///
/// Thread safe: changed from the UI thread, read from the agent API's.
/// </summary>
public sealed class ProfileStore
{
    public static readonly string DefaultPath = Path.Combine(Settings.DataDir, "profiles.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The colours offered, in the order new profiles take them.</summary>
    internal static readonly string[] Palette = ["#E8710A", "#1A73E8", "#188038", "#D93025", "#9334E6", "#F9AB00", "#007B83", "#C5221F"];

    /// <summary>The longest a name may be.</summary>
    internal const int MaxName = 30;

    /// <summary>The most profiles there may be. Each one used costs its own engine storage and memory.</summary>
    internal const int MaxProfiles = 20;

    // The engine allows letters, digits, some punctuation and spaces, up to 64. Gergur's own ids
    // are narrower still, so one read from the file can name a folder and nothing else.
    private static readonly Regex IdPattern = new("^p-[0-9a-f]{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex ColorPattern = new("^#[0-9A-F]{6}$", RegexOptions.CultureInvariant);

    private sealed record ProfileFile(List<BrowserProfile>? Profiles, List<string>? Deleted);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly List<BrowserProfile> _items;
    private readonly List<string> _deleted;
    private readonly bool _unreadable;

    /// <param name="path">Where the list lives. Defaults to the data folder; a test passes its own.</param>
    public ProfileStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        (_items, _deleted, _unreadable) = Load(_path);
    }

    /// <summary>Whether the file was there and could not be read, so no profile can be added or changed this run.</summary>
    public bool Unreadable => _unreadable;

    /// <summary>Raised after any change, so the strip, the menus and an open settings page can redraw.</summary>
    public event EventHandler? Changed;

    /// <summary>Every profile, in the order they were made.</summary>
    public IReadOnlyList<BrowserProfile> Items
    {
        get
        {
            lock (_gate)
                return _items.ToArray();
        }
    }

    /// <summary>The ids of profiles deleted and still to be cleared from disk.</summary>
    internal IReadOnlyList<string> Deleted
    {
        get
        {
            lock (_gate)
                return _deleted.ToArray();
        }
    }

    /// <summary>Whether <paramref name="id"/> is one of Gergur's profile ids, which is all that is ever handed to the engine or named as a folder.</summary>
    internal static bool IsId(string? id) => id is not null && IdPattern.IsMatch(id);

    /// <summary>The profile with this id, or null (the default profile, or one that is gone).</summary>
    public BrowserProfile? Find(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        lock (_gate)
            return _items.FirstOrDefault(p => p.Id == id);
    }

    /// <summary>
    /// The profile a tab coming back (a saved session, a closed tab reopened) is to be in.
    /// One no longer listed goes to the default profile, since its data is gone or going.
    /// While the file could not be read the id is kept as it was: the data is still there,
    /// and putting those tabs in the default profile would have the next save forget which
    /// profile they were in.
    /// </summary>
    public string Resolve(string? id)
    {
        if (!IsId(id))
            return "";
        lock (_gate)
        {
            if (_unreadable)
                return id!;
            return _items.Any(p => p.Id == id) && !_deleted.Contains(id!) ? id! : "";
        }
    }

    /// <summary>A name as kept: one printable line, trimmed, at most <see cref="MaxName"/> characters. Empty when nothing is left.</summary>
    internal static string CleanName(string? name)
    {
        string line = new((name ?? "").Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray());
        line = line.Trim();
        return line.Length > MaxName ? line[..MaxName].TrimEnd() : line;
    }

    /// <summary>A colour as kept (#RRGGBB, upper case), or null when it is not one.</summary>
    internal static string? CleanColor(string? color)
    {
        string upper = (color ?? "").Trim().ToUpperInvariant();
        return ColorPattern.IsMatch(upper) ? upper : null;
    }

    /// <summary>
    /// Makes a profile. Throws <see cref="ArgumentException"/> for a name that is empty, the
    /// default's, or another profile's, and <see cref="IOException"/> when it cannot be saved.
    /// </summary>
    public BrowserProfile Add(string name, Func<string>? newId = null)
    {
        string clean = CheckedName(name, except: null);
        BrowserProfile? made = null;
        Commit((items, deleted) =>
        {
            if (items.Count >= MaxProfiles)
                throw new ArgumentException($"There can be at most {MaxProfiles} profiles.");
            string id;
            do
                id = newId?.Invoke() ?? "p-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            while (items.Any(p => p.Id == id) || deleted.Contains(id));
            if (!IsId(id))
                throw new ArgumentException("not a profile id");
            // The first colour no profile has, so two side by side are told apart.
            string color = Palette.FirstOrDefault(c => !items.Any(p => p.Color == c)) ?? Palette[items.Count % Palette.Length];
            made = new BrowserProfile(id, clean, color);
            items.Add(made);
            return true;
        });
        return made!;
    }

    /// <summary>Renames a profile. Same refusals as <see cref="Add"/>, and for an id that is not a profile.</summary>
    public void Rename(string id, string name)
    {
        string clean = CheckedName(name, except: id);
        Commit((items, _) =>
        {
            int at = IndexOf(items, id);
            if (items[at].Name == clean)
                return false;
            items[at] = items[at] with { Name = clean };
            return true;
        });
    }

    /// <summary>Gives a profile another colour.</summary>
    public void Recolor(string id, string color)
    {
        string clean = CleanColor(color) ?? throw new ArgumentException("That is not a colour.");
        Commit((items, _) =>
        {
            int at = IndexOf(items, id);
            if (items[at].Color == clean)
                return false;
            items[at] = items[at] with { Color = clean };
            return true;
        });
    }

    /// <summary>
    /// Deletes a profile: off the list now, its data (sign-ins, saved passwords, site data)
    /// cleared at the next start. Its open tabs are for the caller to close first.
    /// </summary>
    public void Delete(string id) => Commit((items, deleted) =>
    {
        int at = IndexOf(items, id);
        items.RemoveAt(at);
        if (!deleted.Contains(id))
            deleted.Add(id);
        return true;
    });

    /// <summary>
    /// Where the engine keeps a profile's data: EBWebView\WV2Profile_&lt;its name&gt; in its data
    /// folder (measured on WebView2 156; the default profile is EBWebView\Default).
    /// </summary>
    internal static string DataFolderOf(string userDataFolder, string id)
        => Path.Combine(userDataFolder, "EBWebView", "WV2Profile_" + id);

    /// <summary>
    /// Before the engine starts: removes the data of every deleted profile from
    /// <paramref name="userDataFolder"/> (<see cref="DataFolderOf"/>), and its bookmarks from
    /// <paramref name="dataDir"/> when given (<see cref="ProfileBookmarks.PathFor"/>), and
    /// forgets the ones done. One that cannot be removed now is tried again next start. Never
    /// throws: the browser starts either way.
    /// </summary>
    public void RemoveDeletedData(string userDataFolder, string? dataDir = null)
    {
        try
        {
            Commit((_, deleted) =>
            {
                int before = deleted.Count;
                deleted.RemoveAll(id =>
                {
                    if (!IsId(id))
                        return true;
                    string folder = DataFolderOf(userDataFolder, id);
                    try
                    {
                        if (Directory.Exists(folder))
                            Directory.Delete(folder, recursive: true);
                        if (dataDir is not null)
                            File.Delete(ProfileBookmarks.PathFor(dataDir, id));
                        DebugLog.WriteAlways("a deleted profile's data was removed");
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        DebugLog.WriteAlways($"a deleted profile's data could not be removed yet: {ex.Message}");
                        return false;
                    }
                });
                return deleted.Count != before;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteAlways($"profiles.json could not be updated after clearing deleted profiles: {ex.Message}");
        }
    }

    private string CheckedName(string name, string? except)
    {
        string clean = CleanName(name);
        if (clean.Length == 0)
            throw new ArgumentException("A profile needs a name.");
        if (clean.Equals("Default", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Default is the name of the profile every tab starts in.");
        lock (_gate)
        {
            if (_items.Any(p => p.Id != except && p.Name.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"There is already a profile called {clean}.");
        }
        return clean;
    }

    private static int IndexOf(List<BrowserProfile> items, string id)
    {
        int at = items.FindIndex(p => p.Id == id);
        return at >= 0 ? at : throw new ArgumentException("There is no such profile.");
    }

    private static (List<BrowserProfile> Items, List<string> Deleted, bool Unreadable) Load(string path)
    {
        if (!File.Exists(path))
            return ([], [], false);
        try
        {
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
                return ([], [], false);
            var file = JsonSerializer.Deserialize<ProfileFile>(text) ?? new ProfileFile(null, null);
            var items = file.Profiles ?? [];
            var deleted = file.Deleted ?? [];
            if (items.Any(p => p is null || !IsId(p.Id) || CleanName(p.Name) != p.Name || p.Name.Length == 0 || CleanColor(p.Color) != p.Color)
                || items.Select(p => p.Id).Distinct().Count() != items.Count
                || deleted.Any(id => !IsId(id)))
                throw new JsonException("an entry is not a profile");
            return (items, deleted, false);
        }
        catch (Exception ex)
        {
            DebugLog.WriteAlways($"profiles.json could not be read, so profiles cannot be changed this run: {ex.Message}");
            return ([], [], true);
        }
    }

    /// <summary>
    /// Makes a change and writes it, or puts the list back and throws when it cannot be written.
    /// A change that changes nothing writes nothing. Refused (an IOException) when the file
    /// could not be read at startup.
    /// </summary>
    private void Commit(Func<List<BrowserProfile>, List<string>, bool> change)
    {
        lock (_gate)
        {
            if (_unreadable)
                throw new IOException("Profiles cannot be changed: profiles.json could not be read when Gergur started, and saving now would replace it. "
                    + BookmarkStore.WhatToDo.Replace("bookmarks", "profiles"));
            var before = _items.ToList();
            var deletedBefore = _deleted.ToList();
            if (!change(_items, _deleted))
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                Settings.WriteAtomically(_path, JsonSerializer.Serialize(new ProfileFile(_items, _deleted), JsonOptions));
            }
            catch
            {
                _items.Clear();
                _items.AddRange(before);
                _deleted.Clear();
                _deleted.AddRange(deletedBefore);
                throw;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
