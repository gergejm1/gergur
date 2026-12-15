namespace Gergur.Shopping;

/// <summary>
/// Codes the person copied from the price panel, kept for that store for a while, in memory only,
/// so the store's checkout lists them again (the person asked: the panel went at a click and the
/// code was forgotten). A store is its address's name without www, secure, smile and the like,
/// so a product page on www.newegg.com and the cart on secure.newegg.com are one store. Kept per
/// browser profile, which share nothing else. Codes the store refused here are kept the same way,
/// so they are not offered again when Glitch Deals cannot say so. All of it on the window's thread.
/// </summary>
internal static class CopiedCodes
{
    /// <summary>How long a copied code is kept.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromHours(3);

    /// <summary>The most kept per store.</summary>
    internal const int Most = 5;

    private static readonly Dictionary<string, List<(string Code, DateTime At)>> _byStore = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<(string Code, DateTime At)>> _refused = new(StringComparer.OrdinalIgnoreCase);

    private static string? Key(string? profile, string? url) => StoreOf(url) is { } store ? (profile ?? "") + "|" + store : null;

    /// <summary>The store an address belongs to, or null for one that is not an address.</summary>
    internal static string? StoreOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return null;
        string host = uri.Host.ToLowerInvariant();
        foreach (string front in new[] { "www.", "secure.", "smile.", "shop.", "store.", "checkout.", "m." })
        {
            if (host.StartsWith(front, StringComparison.Ordinal) && host.Count(c => c == '.') >= 2)
            {
                host = host[front.Length..];
                break;
            }
        }
        return host;
    }

    internal static void Note(string? profile, string? url, string code, DateTime? now = null) => Add(_byStore, profile, url, code, now);

    /// <summary>A code the store refused here.</summary>
    internal static void NoteRefused(string? profile, string? url, string code, DateTime? now = null) => Add(_refused, profile, url, code, now);

    private static void Add(Dictionary<string, List<(string Code, DateTime At)>> into, string? profile, string? url, string code, DateTime? now)
    {
        if (Key(profile, url) is not { } store || GlitchDeals.CleanCode(code) is not { } clean)
            return;
        var at = now ?? DateTime.UtcNow;
        if (!into.TryGetValue(store, out var list))
            into[store] = list = new();
        list.RemoveAll(c => c.Code == clean);
        list.Insert(0, (clean, at));
        if (list.Count > Most)
            list.RemoveRange(Most, list.Count - Most);
    }

    /// <summary>The codes copied for this address's store lately, newest first.</summary>
    internal static IReadOnlyList<string> For(string? profile, string? url, DateTime? now = null) => Read(_byStore, profile, url, now);

    /// <summary>The codes this address's store refused lately.</summary>
    internal static IReadOnlyList<string> RefusedAt(string? profile, string? url, DateTime? now = null) => Read(_refused, profile, url, now);

    private static IReadOnlyList<string> Read(Dictionary<string, List<(string Code, DateTime At)>> from, string? profile, string? url, DateTime? now)
    {
        if (Key(profile, url) is not { } store || !from.TryGetValue(store, out var list))
            return [];
        var at = now ?? DateTime.UtcNow;
        list.RemoveAll(c => at - c.At > Kept);
        if (list.Count == 0)
        {
            from.Remove(store);
            return [];
        }
        return list.Select(c => c.Code).ToList();
    }

    /// <summary>For tests.</summary>
    internal static void Clear()
    {
        _byStore.Clear();
        _refused.Clear();
    }
}
