using System.Text.Json;

namespace Gergur.Music;

/// <summary>A song the panel named: what it was, how it was named, where, and when.</summary>
internal sealed record HeardSong(string Title, string Artist, string Source, string Site, DateTime AtUtc);

/// <summary>
/// The songs "What song is this?" named, newest first, kept in <c>songs\heard.json</c> in the
/// data folder so the panel can list them after it closes and after a restart (asked for
/// 2026-11-15: "keep a history of the songs so it's easy for me"). Only on this computer.
/// A file that is there but cannot be read is never written over, like the bookmarks: the
/// list starts empty for that run and nothing is saved. UI thread only.
/// </summary>
internal sealed class SongHistory
{
    /// <summary>The most kept; the oldest goes past it.</summary>
    public const int Most = 100;

    private readonly string _path;
    private List<HeardSong>? _songs;
    private bool _unreadable;

    public SongHistory(string path) => _path = path;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<HeardSong> Songs => Load();

    /// <summary>Whether the file could not be read, so nothing is saved this run.</summary>
    public bool Unreadable
    {
        get
        {
            Load();
            return _unreadable;
        }
    }

    /// <summary>
    /// Adds a song named now, first. The same song named again moves to the top rather than
    /// being listed twice. Saved at once; a save that fails is logged and the list kept in memory.
    /// </summary>
    public void Add(HeardSong song)
    {
        var songs = Load();
        songs.RemoveAll(s => SongCatalog.SameSong(s.Title, s.Artist, song.Title, song.Artist));
        songs.Insert(0, song);
        if (songs.Count > Most)
            songs.RemoveRange(Most, songs.Count - Most);
        Save();
    }

    /// <summary>Forgets every song.</summary>
    public void Clear()
    {
        Load().Clear();
        Save();
    }

    private List<HeardSong> Load()
    {
        if (_songs is not null)
            return _songs;
        _songs = new List<HeardSong>();
        try
        {
            if (!File.Exists(_path))
                return _songs;
            string text = File.ReadAllText(_path);
            if (text.Trim().Length == 0)
                return _songs;
            var read = JsonSerializer.Deserialize<List<HeardSong>>(text);
            if (read is null || read.Any(s => s is null || s.Title is null || s.Artist is null || s.Source is null || s.Site is null))
            {
                _unreadable = true;
                return _songs;
            }
            _songs.AddRange(read.Take(Most));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _unreadable = true;
            Gergur.Diagnostics.DebugLog.WriteAlways($"the song history could not be read, so it is not saved this run: {ex.GetType().Name}");
        }
        return _songs;
    }

    private void Save()
    {
        if (_unreadable || _songs is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_songs, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(_path + ".tmp"); } catch (Exception gone) when (gone is IOException or UnauthorizedAccessException) { }
            Gergur.Diagnostics.DebugLog.WriteAlways($"the song history could not be saved: {ex.GetType().Name}");
        }
    }
}
