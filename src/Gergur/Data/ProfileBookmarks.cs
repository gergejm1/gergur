using Gergur.App;

namespace Gergur.Data;

/// <summary>
/// Every profile's bookmarks, each its own list in its own file: the person asked that a
/// profile's bookmarks be completely different from the default one's, not shared. The
/// default profile keeps <c>bookmarks.json</c>, where bookmarks always were; a profile's are
/// <c>bookmarks-&lt;id&gt;.json</c> beside it (<see cref="PathFor"/>), read the first time
/// something asks for them. A deleted profile's file goes with its data at the next start
/// (<see cref="ProfileStore.RemoveDeletedData"/>).
/// </summary>
public sealed class ProfileBookmarks
{
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly Dictionary<string, BookmarkStore> _stores = new(StringComparer.Ordinal);

    /// <param name="dir">The folder the lists live in. Defaults to the data folder; a test passes its own.</param>
    public ProfileBookmarks(string? dir = null)
    {
        _dir = dir ?? Settings.DataDir;
    }

    /// <summary>Raised after a change to any profile's list; the sender is that list's store.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The file a profile's bookmarks are in. Anything that is not one of Gergur's profile ids
    /// is the default profile, so a name read from anywhere can only ever name these files.
    /// </summary>
    internal static string PathFor(string dir, string? profile)
        => ProfileStore.IsId(profile) ? Path.Combine(dir, $"bookmarks-{profile}.json") : Path.Combine(dir, "bookmarks.json");

    /// <summary>The bookmarks of <paramref name="profile"/> (the empty string for the default one).</summary>
    public BookmarkStore For(string? profile)
    {
        string key = ProfileStore.IsId(profile) ? profile! : "";
        lock (_gate)
        {
            if (!_stores.TryGetValue(key, out var store))
            {
                store = new BookmarkStore(PathFor(_dir, key));
                store.Changed += (sender, e) => Changed?.Invoke(sender, e);
                _stores[key] = store;
            }
            return store;
        }
    }
}
