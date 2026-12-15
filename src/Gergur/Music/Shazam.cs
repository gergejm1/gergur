using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gergur.App;
using Gergur.Diagnostics;

namespace Gergur.Music;

/// <summary>What Shazam answered: a song, or <see cref="Title"/> null when it knew none.</summary>
internal sealed record ShazamAnswer(string? Title, string? Artist);

/// <summary>Who answers "what song is this?" over the internet; a test hands in a stand-in.</summary>
internal interface ISongService
{
    /// <summary>Whether a question can be put to it at all (installed and switched on).</summary>
    bool Ready { get; }

    /// <summary>
    /// Asks about <paramref name="samples"/> (mono, 16 bit, <paramref name="rate"/> Hz). Null when
    /// it could not be asked (missing, failed, timed out), so the caller can fall back; an answer
    /// with no title when it was asked and knew no song.
    /// </summary>
    Task<ShazamAnswer?> RecognizeAsync(short[] samples, int rate);
}

/// <summary>
/// Shazam, through SongRec (github.com/marin-m/SongRec, GPLv3), an open source Shazam client
/// run as a program of its own, never built into Gergur: the clip is written to a temporary WAV
/// file, <c>songrec.exe audio-file-to-recognized-song</c> turns it into Shazam's fingerprint
/// and asks Shazam's servers, and its JSON answer is read for the title and artist. Only that
/// fingerprint leaves the computer, not the audio, and it goes directly, not through the vpn.
/// SongRec lives unpacked in the data folder (<see cref="DefaultExe"/>); without it, nothing
/// changes from before. Asked for 2026-11-15: the local library was "not good".
/// </summary>
internal sealed class Shazam : ISongService
{
    /// <summary>How long one question may take, answer read included, before SongRec is ended; measured at about 3 s.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>How long SongRec is given to go once ended, so its clip can be deleted.</summary>
    internal static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(5);

    /// <summary>A clip left behind (a crash, a file still held) is deleted at the next question once this old.</summary>
    internal static readonly TimeSpan StaleClip = TimeSpan.FromHours(1);

    /// <summary>How long whether SongRec is there is believed, so the window's thread does not look on every call.</summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

    /// <summary>The most of SongRec's answer read; Shazam's is about 20 KB.</summary>
    internal const int MaxAnswer = 1 << 20;

    /// <summary>Shortest clip asked about: Shazam needs a few seconds to say anything.</summary>
    internal const double MinSeconds = 3;

    public static string DefaultExe => Path.Combine(Settings.DataDir, "songrec", "songrec.exe");

    private readonly string _exe;
    private readonly Func<bool> _on;
    private readonly TimeSpan _limit;
    private readonly string _dir;
    private bool _swept;
    private bool _there;
    private bool _looked;
    private long _lookedAt;

    /// <param name="on">The setting, read on each question.</param>
    /// <param name="exe">SongRec; a test passes a stand-in.</param>
    /// <param name="limit">How long one question may take; null is <see cref="Limit"/>.</param>
    /// <param name="clips">Where clips are written; null is %TEMP%\gergur-songrec.</param>
    public Shazam(Func<bool> on, string? exe = null, TimeSpan? limit = null, string? clips = null)
    {
        _on = on;
        _exe = exe ?? DefaultExe;
        _limit = limit ?? Limit;
        _dir = clips ?? Path.Combine(Path.GetTempPath(), "gergur-songrec");
    }

    public bool Ready => _on() && There();

    private bool There()
    {
        long now = Environment.TickCount64;
        if (!_looked || now - _lookedAt >= (long)LookEvery.TotalMilliseconds)
        {
            _there = File.Exists(_exe);
            _lookedAt = now;
            _looked = true;
        }
        return _there;
    }

    public async Task<ShazamAnswer?> RecognizeAsync(short[] samples, int rate)
    {
        if (!Ready || rate <= 0 || samples.Length < MinSeconds * rate)
            return null;
        string dir = _dir;
        string wav = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            Directory.CreateDirectory(dir);
            if (!_swept)
            {
                _swept = true;
                SweepStale(dir);
            }
            await File.WriteAllBytesAsync(wav, Wav(samples, rate)).ConfigureAwait(false);
            var start = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(_exe)!,
            };
            start.ArgumentList.Add("audio-file-to-recognized-song");
            start.ArgumentList.Add(wav);
            using var process = Process.Start(start);
            if (process is null)
                return null;
            var output = ReadBoundedAsync(process.StandardOutput);
            // Thrown away as it comes, so a chatty error stream can neither fill its pipe and
            // stall SongRec nor fill memory; its failure is nothing to anyone.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null).ContinueWith(
                t => _ = t.Exception, TaskScheduler.Default);
            // One limit for the whole call, the answer's reading included: a program SongRec
            // starts could hold its output open after SongRec itself has gone.
            using var limit = new CancellationTokenSource(_limit);
            string text;
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                text = await output.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await EndAsync(process).ConfigureAwait(false);
                DebugLog.WriteAlways("what song is this: SongRec took too long and was ended");
                return null;
            }
            var answer = Parse(text);
            if (answer is null)
                DebugLog.WriteAlways($"what song is this: SongRec gave no answer (exit {process.ExitCode})");
            return answer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            DebugLog.WriteAlways($"what song is this: SongRec could not be run: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            try { File.Delete(wav); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Ends SongRec and what it started, and waits a moment for it to go, so its clip can be deleted.</summary>
    private static async Task EndAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
        {
            DebugLog.WriteAlways($"what song is this: SongRec could not all be ended: {ex.GetType().Name}");
        }
        try
        {
            using var grace = new CancellationTokenSource(EndGrace);
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
        }
    }

    /// <summary>Clips left from before (a crash, a file that could not be deleted) once they are <see cref="StaleClip"/> old.</summary>
    private static void SweepStale(string dir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.wav"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > StaleClip)
                        File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (text.Length < MaxAnswer)
                text.Append(buffer, 0, Math.Min(read, MaxAnswer - text.Length));
        }
        return text.ToString();
    }

    /// <summary>
    /// SongRec's answer read: Shazam's JSON (anything printed around it ignored). A <c>track</c>
    /// with a title is a song; a <c>matches</c> list and no track is Shazam knowing none; anything
    /// else is no answer. The title and artist are cut to one printable line.
    /// </summary>
    internal static ShazamAnswer? Parse(string text)
    {
        int open = text.IndexOf('{'), close = text.LastIndexOf('}');
        if (open < 0 || close < open)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(text.AsMemory(open, close - open + 1));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("track", out var track) && track.ValueKind == JsonValueKind.Object
                && track.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
                && Shopping.ProductPage.Line(title.GetString()!, 200) is { Length: > 0 } name)
            {
                string? artist = track.TryGetProperty("subtitle", out var sub) && sub.ValueKind == JsonValueKind.String
                    ? Shopping.ProductPage.Line(sub.GetString()!, 200)
                    : null;
                return new ShazamAnswer(name, artist);
            }
            // A matches list without a usable track (even a non-empty one) is read as not known:
            // nothing to name is nothing to show.
            return root.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array
                ? new ShazamAnswer(null, null)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Mono 16 bit PCM as a WAV file.</summary>
    internal static byte[] Wav(short[] samples, int rate)
    {
        int data = samples.Length * 2;
        using var stream = new MemoryStream(44 + data);
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8);
        w.Write(36 + data);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);      // PCM
        w.Write((short)1);      // mono
        w.Write(rate);
        w.Write(rate * 2);      // bytes a second
        w.Write((short)2);      // bytes a frame
        w.Write((short)16);     // bits
        w.Write("data"u8);
        w.Write(data);
        foreach (var s in samples)
            w.Write(s);
        w.Flush();
        return stream.ToArray();
    }
}
