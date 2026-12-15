using System.Text.Json;
using Gergur.Music;
using Gergur.UI;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// The song recognizer away from any page: names from video titles, which pages are songs,
/// reading the page's answer, the library on disk, matching synthetic songs under noise, and
/// the listener learning and answering with stand-in tabs. Real songs and real YouTube are the
/// live run in the scratchpad.
/// </summary>
public sealed class SongRecognizerTests : IDisposable
{
    private const int Rate = AudioFingerprint.SampleRate;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gergur-songs-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    // ---- names ----

    [Theory]
    [InlineData("Luis Fonsi - Despacito ft. Daddy Yankee", "LuisFonsiVEVO", "Despacito ft. Daddy Yankee", "Luis Fonsi")]
    [InlineData("Ed Sheeran - Shape of You (Official Music Video)", "Ed Sheeran", "Shape of You", "Ed Sheeran")]
    [InlineData("Shape of You", "Ed Sheeran - Topic", "Shape of You", "Ed Sheeran")]
    [InlineData("Some - Title", "Band - Topic", "Some - Title", "Band")]
    [InlineData("PSY - GANGNAM STYLE M/V", "officialpsy", "GANGNAM STYLE", "PSY")]
    [InlineData("Song [Lyrics]", "Singer", "Song", "Singer")]
    [InlineData("Bohemian Rhapsody (Remastered 2011)", "Queen Official", "Bohemian Rhapsody", "Queen Official")]
    [InlineData("Live at the Hall (Part 2)", "Band", "Live at the Hall (Part 2)", "Band")]
    [InlineData("Song", "VEVO", "Song", "VEVO")]
    public void NamesComeFromTheVideoTitleAndChannel(string title, string channel, string song, string artist)
    {
        var (t, a) = SongNames.FromVideo(title, channel);
        Assert.Equal(song, t);
        Assert.Equal(artist, a);
    }

    // ---- which pages are songs ----

    private static PageHearing Page(string host = "www.youtube.com", string id = "kJQP7kiw5Fk", string? aboutId = null,
        string category = "Music", int seconds = 282, bool live = false, string sessionTitle = "", string sessionArtist = "", bool noAbout = false)
        => new(host, id, noAbout ? null : new PlayerAbout(aboutId ?? id, "Luis Fonsi - Despacito ft. Daddy Yankee", "LuisFonsiVEVO", seconds, live, category, ""),
            sessionTitle, sessionArtist, false, "", []);

    [Fact]
    public void AYouTubeVideoFiledUnderMusicIsASong()
    {
        var info = SongPage.Judge(Page());
        Assert.NotNull(info);
        Assert.Equal("youtube:kJQP7kiw5Fk", info.Key);
        Assert.Equal("Despacito ft. Daddy Yankee", info.Title);
        Assert.Equal("Luis Fonsi", info.Artist);
        Assert.Equal("youtube.com", info.Site);
        Assert.Equal(282, info.Seconds);
        Assert.NotNull(SongPage.Judge(Page(host: "m.youtube.com")));
        Assert.NotNull(SongPage.Judge(Page(host: "YouTube.com")));
    }

    [Fact]
    public void WhatIsNotASongIsNotLearned()
    {
        Assert.Null(SongPage.Judge(Page(category: "Education")));          // a talk
        Assert.Null(SongPage.Judge(Page(live: true)));                     // a live stream
        Assert.Null(SongPage.Judge(Page(seconds: SongPage.LongestSong + 1))); // a mix or an album
        Assert.Null(SongPage.Judge(Page(seconds: 0)));                     // length not known on youtube.com
        Assert.Null(SongPage.Judge(Page(aboutId: "dQw4w9WgXcQ")));         // the player still on the last song
        Assert.Null(SongPage.Judge(Page(id: "")));                         // no video
        Assert.Null(SongPage.Judge(Page(id: "short")));                    // not an id
        Assert.Null(SongPage.Judge(Page(noAbout: true)));                  // no player
        Assert.Null(SongPage.Judge(Page(host: "www.youtube.com.evil.example")));
        Assert.Null(SongPage.Judge(Page(host: "soundcloud.com")));
        Assert.NotNull(SongPage.Judge(Page(seconds: SongPage.LongestSong)));
    }

    [Fact]
    public void YouTubeMusicIsASongWithTheNamesItGivesWindows()
    {
        var info = SongPage.Judge(Page(host: "music.youtube.com", category: "", sessionTitle: "Despacito", sessionArtist: "Luis Fonsi & Daddy Yankee"));
        Assert.NotNull(info);
        Assert.Equal("Despacito", info.Title);
        Assert.Equal("Luis Fonsi & Daddy Yankee", info.Artist);
        Assert.Equal("music.youtube.com", info.Site);
        // The same video on either site is one song.
        Assert.Equal(SongPage.Judge(Page())!.Key, info.Key);
        // Without names from the page, the video's own.
        Assert.Equal("Despacito ft. Daddy Yankee", SongPage.Judge(Page(host: "music.youtube.com", category: ""))!.Title);
        Assert.Null(SongPage.Judge(Page(host: "music.youtube.com", live: true)));
    }

    // ---- reading the page's answer ----

    private static string Engine(object answer) => JsonSerializer.Serialize(JsonSerializer.Serialize(answer));

    private static string Pcm(params short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(2 * i), samples[i]);
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public void ThePagesAnswerIsRead()
    {
        var page = SongPage.Parse(Engine(new
        {
            host = "www.youtube.com",
            id = "kJQP7kiw5Fk",
            about = new { id = "kJQP7kiw5Fk", title = "A\u0007 song\n", author = "Band", seconds = 200, live = false, category = "Music", type = "" },
            session = new { title = "Song", artist = "Band" },
            ad = false,
            heard = new { state = "running", parts = new object[] { new { id = "old", pcm = Pcm(1, -2) }, new { id = "kJQP7kiw5Fk", pcm = Pcm(short.MaxValue, short.MinValue, 0) }, new { id = "x", pcm = "" } } },
        }));
        Assert.NotNull(page);
        Assert.Equal("kJQP7kiw5Fk", page.VideoId);
        Assert.Equal("A song", page.About!.Title);   // one clean line
        Assert.Equal(200, page.About.Seconds);
        Assert.Equal("Song", page.SessionTitle);
        Assert.True(page.Listening);
        Assert.Equal("running", page.AudioState);
        Assert.Equal(2, page.Parts.Count);           // the empty one left out
        Assert.Equal([1, -2], page.Parts[0].Samples);
        Assert.Equal([short.MaxValue, short.MinValue, 0], page.Parts[1].Samples);
    }

    [Fact]
    public void AnAnswerThatIsNotOneIsRefused()
    {
        Assert.Null(SongPage.Parse(null));
        Assert.Null(SongPage.Parse("null"));
        Assert.Null(SongPage.Parse("{}"));                        // not a string holding JSON
        Assert.Null(SongPage.Parse(JsonSerializer.Serialize("[1]")));
        Assert.Null(SongPage.Parse(JsonSerializer.Serialize("not json")));
        Assert.Null(SongPage.Parse(Engine(new { heard = new { parts = new object[] { new { id = "a", pcm = "@@@" } } } })));
        Assert.Null(SongPage.Parse(Engine(new { heard = new { parts = new object[] { new { id = "a", pcm = Convert.ToBase64String(new byte[3]) } } } })));
        Assert.Null(SongPage.Parse(Engine(new { heard = new { parts = new object[] { 5 } } })));
        // More audio than the page can hold.
        var tooMuch = new short[(SongPage.KeptSeconds + 2) * Rate];
        Assert.Null(SongPage.Parse(Engine(new { heard = new { parts = new object[] { new { id = "a", pcm = Pcm(tooMuch) } } } })));
        // Fields of the wrong kind read as missing rather than as values.
        var odd = SongPage.Parse(Engine(new { host = 5, about = new { id = 7, seconds = "12", live = "true" } }));
        Assert.NotNull(odd);
        Assert.Equal("", odd.Host);
        Assert.Equal(0, odd.About!.Seconds);
        Assert.False(odd.About.Live);
        Assert.False(odd.Listening);
    }

    [Fact]
    public void TheScriptSaysWhetherToStartListening()
    {
        Assert.Contains("if (!ear && true)", SongPage.TakeScript(true));
        Assert.Contains("if (!ear && false)", SongPage.TakeScript(false));
        Assert.DoesNotContain("__", SongPage.TakeScript(true));
        Assert.Contains("RATE = 11025, KEEP = 20 * RATE, IDLE = 15000", SongPage.TakeScript(true));
    }

    // ---- synthetic songs ----

    /// <summary>A made-up song: a few notes at a time, each a fraction of a second, from a seed.</summary>
    internal static float[] Song(int seed, double seconds)
    {
        var rng = new Random(seed);
        var x = new float[(int)(seconds * Rate)];
        for (int voice = 0; voice < 3; voice++)
        {
            int at = 0;
            while (at < x.Length)
            {
                int len = (int)(Rate * (0.15 + rng.NextDouble() * 0.25));
                double f = 150 + rng.NextDouble() * 2500;
                double amp = 0.1 + rng.NextDouble() * 0.2;
                for (int i = 0; i < len && at + i < x.Length; i++)
                {
                    double env = Math.Min(1, Math.Min(i, len - i) / (Rate * 0.01));
                    x[at + i] += (float)(amp * env * Math.Sin(2 * Math.PI * f * i / Rate));
                }
                at += len;
            }
        }
        return x;
    }

    private static float[] WithNoise(ReadOnlySpan<float> clip, int seed, double noiseOverSong)
    {
        var rng = new Random(seed);
        double rms = Math.Sqrt(clip.ToArray().Average(v => (double)v * v));
        var noisy = new float[clip.Length];
        // Talk-like noise: bursts of a few random tones, changing quickly.
        double f = 300;
        for (int i = 0; i < clip.Length; i++)
        {
            if (i % 600 == 0)
                f = 120 + rng.NextDouble() * 900;
            noisy[i] = clip[i] + (float)(rms * noiseOverSong * (Math.Sin(2 * Math.PI * f * i / Rate) + 0.5 * (rng.NextDouble() * 2 - 1)));
        }
        return noisy;
    }

    private static short[] ToShorts(ReadOnlySpan<float> x)
    {
        var s = new short[x.Length];
        for (int i = 0; i < x.Length; i++)
            s[i] = (short)Math.Clamp(Math.Round(x[i] * 32767), short.MinValue, short.MaxValue);
        return s;
    }

    private static SongInfo Info(string id, string title = "Song", int seconds = 0) => new("youtube:" + id, title, "Band", "youtube.com", seconds);

    // ---- the library ----

    [Fact]
    public void ASongIsFoundUnderNoiseAndAnUnknownOneIsNot()
    {
        var library = new SongLibrary(_folder);
        var a = Song(1, 40);
        var b = Song(2, 40);
        Assert.True(library.Put(Info("aaaaaaaaaaa", "A"), 40, AudioFingerprint.Landmarks(a), DateTime.UtcNow));
        Assert.True(library.Put(Info("bbbbbbbbbbb", "B"), 40, AudioFingerprint.Landmarks(b), DateTime.UtcNow));

        // This jammer is one loud tone at a time, harsher on peaks than a voice; at the same
        // level as the song it took most of them (score 9). Real talk at the same level is the
        // live run, and the offline measurements in CLAUDE.md.
        var found = library.Identify(WithNoise(a.AsSpan(15 * Rate + 1234, 10 * Rate), 9, 0.5), DateTime.UtcNow);
        Assert.True(found.Song?.Title == "A", $"score {found.Score}, next best {found.RunnerUp}");
        Assert.True(found.Score >= SongLibrary.MinScore);
        Assert.Equal(2, found.Known);
        Assert.Equal("B", library.Identify(b.AsSpan(3 * Rate, 10 * Rate), DateTime.UtcNow).Song?.Title);

        var unknown = library.Identify(WithNoise(Song(3, 12).AsSpan(Rate, 10 * Rate), 4, 1.0), DateTime.UtcNow);
        Assert.Null(unknown.Song);
        Assert.Equal(2, unknown.Known);
        Assert.Null(library.Identify(new float[10 * Rate], DateTime.UtcNow).Song);   // silence
    }

    [Fact]
    public void TheRuleNeedsEnoughAgreementAndALead()
    {
        Assert.False(SongLibrary.Matches(9, 0));
        Assert.True(SongLibrary.Matches(10, 0));
        Assert.True(SongLibrary.Matches(30, 10));
        Assert.False(SongLibrary.Matches(29, 10));
    }

    [Fact]
    public void ALongerHearingReplacesAShorterOneAndTheLibraryReadsBack()
    {
        var library = new SongLibrary(_folder);
        var marks = AudioFingerprint.Landmarks(Song(1, 35));
        Assert.True(library.Put(Info("aaaaaaaaaaa", "First"), 35, marks, DateTime.UtcNow));
        Assert.False(library.Put(Info("aaaaaaaaaaa", "Shorter"), 30, marks, DateTime.UtcNow));
        Assert.False(library.Put(Info("aaaaaaaaaaa", "Same"), 35, marks, DateTime.UtcNow));
        Assert.True(library.Put(Info("aaaaaaaaaaa", "Longer"), 90, marks, DateTime.UtcNow));
        Assert.False(library.Put(Info("bbbbbbbbbbb"), 30, [], DateTime.UtcNow));   // nothing heard

        var again = new SongLibrary(_folder);
        var song = Assert.Single(again.Songs);
        Assert.Equal("Longer", song.Title);
        Assert.Equal(90, again.SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.Equal(0, again.SecondsOf("youtube:bbbbbbbbbbb"));
        Assert.Equal(marks, SongLibrary.ReadLandmarks(Path.Combine(_folder, song.Id + ".fp")));
        Assert.Equal([song.Id + ".fp", "songs.json"], Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }

    [Fact]
    public void PastTheLimitTheSongLearnedLongestAgoGoes()
    {
        var library = new SongLibrary(_folder, maxSongs: 2);
        var marks = AudioFingerprint.Landmarks(Song(1, 5));
        var t = new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, marks, t);
        library.Put(Info("bbbbbbbbbbb", "B"), 30, marks, t.AddMinutes(1));
        int idOfA = library.Songs.Single(s => s.Title == "A").Id;
        library.Put(Info("ccccccccccc", "C"), 30, marks, t.AddMinutes(2));
        Assert.Equal(["B", "C"], library.Songs.Select(s => s.Title).Order());
        Assert.False(File.Exists(Path.Combine(_folder, idOfA + ".fp")));
        Assert.Equal(2, Directory.GetFiles(_folder, "*.fp").Length);
    }

    [Fact]
    public void AListThatCannotBeReadIsNeverWrittenOver()
    {
        Directory.CreateDirectory(_folder);
        string list = Path.Combine(_folder, "songs.json");
        File.WriteAllText(list, "{ not a list");
        var library = new SongLibrary(_folder);
        Assert.True(library.Unreadable);
        Assert.False(library.Put(Info("aaaaaaaaaaa"), 30, AudioFingerprint.Landmarks(Song(1, 5)), DateTime.UtcNow));
        Assert.Equal("{ not a list", File.ReadAllText(list));
        Assert.Empty(Directory.GetFiles(_folder, "*.fp"));

        File.WriteAllText(list, """[{"Id":1,"Key":"youtube:a","Title":"A","Artist":"","Site":"","LearnedUtc":"2026-11-04T00:00:00Z","Seconds":30},{"Id":1,"Key":"youtube:b","Title":"B","Artist":"","Site":"","LearnedUtc":"2026-11-04T00:00:00Z","Seconds":30}]""");
        Assert.True(new SongLibrary(_folder).Unreadable);   // two songs with one file
    }

    [Fact]
    public void AFingerprintFileThatIsNotOneIsSkipped()
    {
        var library = new SongLibrary(_folder);
        library.Put(Info("aaaaaaaaaaa", "A"), 40, AudioFingerprint.Landmarks(Song(1, 40)), DateTime.UtcNow);
        string file = Directory.GetFiles(_folder, "*.fp").Single();
        File.WriteAllBytes(file, File.ReadAllBytes(file)[..100]);
        Assert.Null(SongLibrary.ReadLandmarks(file));
        Assert.Null(SongLibrary.ReadLandmarks(Path.Combine(_folder, "missing.fp")));
        var answer = new SongLibrary(_folder).Identify(Song(1, 40).AsSpan(Rate, 10 * Rate), DateTime.UtcNow);
        Assert.Null(answer.Song);
        Assert.Equal(0, answer.Known);
    }

    [Fact]
    public void TheIndexIsLetGoWhenNoQuestionNeedsIt()
    {
        var library = new SongLibrary(_folder);
        var t = DateTime.UtcNow;
        library.Put(Info("aaaaaaaaaaa"), 30, AudioFingerprint.Landmarks(Song(1, 30)), t);
        library.Prepare(t);
        Assert.True(library.HoldsIndex);
        library.ReleaseIdle(t + SongLibrary.IndexKept);
        Assert.True(library.HoldsIndex);
        library.ReleaseIdle(t + SongLibrary.IndexKept + TimeSpan.FromSeconds(1));
        Assert.False(library.HoldsIndex);
    }

    [Fact]
    public void ASongLearnedAfterTheIndexWasBuiltIsFound()
    {
        var library = new SongLibrary(_folder);
        var a = Song(1, 30);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, AudioFingerprint.Landmarks(a), DateTime.UtcNow);
        library.Prepare(DateTime.UtcNow);
        var b = Song(2, 30);
        library.Put(Info("bbbbbbbbbbb", "B"), 30, AudioFingerprint.Landmarks(b), DateTime.UtcNow);
        Assert.Equal("B", library.Identify(b.AsSpan(5 * Rate, 10 * Rate), DateTime.UtcNow).Song?.Title);
    }

    // ---- the listener ----

    /// <summary>A tab that plays a made-up song, and a page that answers as the take script does.</summary>
    private sealed class FakeTab(string host, string videoId, float[] audio, string category = "Music", int seconds = 200) : IHearingTab
    {
        public string Url { get; set; } = "https://" + host + "/watch?v=" + videoId;
        public float[] Audio { get; set; } = audio;
        public string EarName { get; set; } = "ear1";
        public string? PageHost { get; set; }
        public Action? OnHear { get; set; }
        public bool IsPlayingAudio { get; set; } = true;
        public DateTime? SoundStartedUtc { get; set; } = DateTime.UtcNow;
        public bool Ear { get; private set; }
        public int Reads { get; private set; }
        public int Stops { get; private set; }
        public int At { get; set; }
        private int _delivered;
        public string VideoId { get; set; } = videoId;

        public Task<string?> HearAsync(string js, TimeSpan budget)
        {
            if (js == SongPage.StopScript)
            {
                Ear = false;
                Stops++;
                return Task.FromResult<string?>("true");
            }
            Reads++;
            OnHear?.Invoke();
            if (js.Contains("if (!ear && true)", StringComparison.Ordinal))
                Ear = true;
            object? heard = null;
            if (Ear)
            {
                var parts = new List<object>();
                if (IsPlayingAudio && At < Audio.Length)
                {
                    // 2.5 s a read, to the sample: 27562 and 27563 in turn.
                    int n = Math.Min((int)Math.Round((_delivered + 1) * 2.5 * Rate) - (int)Math.Round(_delivered * 2.5 * Rate), Audio.Length - At);
                    _delivered++;
                    var pcm = ToShorts(Audio.AsSpan(At, n));
                    At += n;
                    var bytes = new byte[pcm.Length * 2];
                    Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
                    parts.Add(new { id = VideoId, pcm = Convert.ToBase64String(bytes) });
                }
                heard = new { state = "running", ear = EarName, parts };
            }
            var about = new { id = VideoId, title = "Band - Song " + VideoId, author = "BandVEVO", seconds, live = false, category, type = "" };
            return Task.FromResult<string?>(Engine(new { host = PageHost ?? host, id = VideoId, about, session = (object?)null, ad = false, heard }));
        }
    }

    private static Func<Action, Task> Inline => a => { a(); return Task.CompletedTask; };

    private static async Task<DateTime> TickFor(SongListener ear, IHearingTab[] tabs, DateTime t, int ticks)
    {
        for (int i = 0; i < ticks; i++)
        {
            t += SongListener.Every;
            await ear.Tick(tabs, t);
        }
        return t;
    }

    [Fact]
    public async Task ASongPlayedIsLearnedAndKeptAsItGoes()
    {
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120), seconds: 200);
        var ear = new SongListener(() => library, () => true, Inline);
        var t = DateTime.UtcNow;

        // The first read only looks: the page is judged before it is listened to.
        t = await TickFor(ear, [tab], t, 1);
        Assert.False(tab.Ear);
        t = await TickFor(ear, [tab], t, 1);
        Assert.True(tab.Ear);

        // Kept once 30 s are heard (12 reads of 2.5 s), and again 60 s later.
        t = await TickFor(ear, [tab], t, 10);
        Assert.Equal(0, library.Count);
        t = await TickFor(ear, [tab], t, 1);
        await ear.Work;
        var song = Assert.Single(library.Songs);
        Assert.Equal("youtube:aaaaaaaaaaa", song.Key);
        Assert.Equal("Song aaaaaaaaaaa", song.Title);
        Assert.Equal("Band", song.Artist);
        Assert.Equal(30, song.Seconds);
        t = await TickFor(ear, [tab], t, 24);
        await ear.Work;
        Assert.Equal(90, library.SecondsOf("youtube:aaaaaaaaaaa"));

        // The audio ends at 120 s and nothing more is heard: a minute later the song is done
        // with, and what was heard after the last keep is kept.
        t = await TickFor(ear, [tab], t, 12);
        await ear.Work;
        Assert.Equal(90, library.SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.NotNull(ear.Learning);
        t = await TickFor(ear, [tab], t, 26);
        await ear.Work;
        Assert.Equal(120, library.SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.Null(ear.Learning);
    }

    [Fact]
    public async Task ASongHeardInFullIsNotListenedToAgain()
    {
        var library = new SongLibrary(_folder);
        library.Put(Info("aaaaaaaaaaa", seconds: 100), 90, AudioFingerprint.Landmarks(Song(1, 10)), DateTime.UtcNow);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120), seconds: 100);
        var ear = new SongListener(() => library, () => true, Inline);
        await TickFor(ear, [tab], DateTime.UtcNow, 6);
        Assert.False(tab.Ear);
        Assert.Equal(6, tab.Reads);
    }

    [Fact]
    public async Task ASongSeenThroughEndsAndIsNotLearnedTwiceThisRun()
    {
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 60), seconds: 50);
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [tab], DateTime.UtcNow, 20);
        await ear.Work;
        // 35 s of a 50 s song is all of it, give or take its last moments.
        Assert.InRange(library.SecondsOf("youtube:aaaaaaaaaaa"), SongListener.Target(Info("x", seconds: 50)) - SongListener.WholeSongSlack, 40);
        Assert.Null(ear.Learning);
        int reads = tab.Reads;
        tab.At = 0;
        await TickFor(ear, [tab], t, 4);
        Assert.Equal(reads + 4, tab.Reads);
        Assert.Null(ear.Learning);
    }

    [Fact]
    public async Task NothingIsLearnedWithLearningOffOrFromATalk()
    {
        var library = new SongLibrary(_folder);
        var music = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120));
        var off = new SongListener(() => library, () => false, Inline);
        await TickFor(off, [music], DateTime.UtcNow, 20);
        Assert.Equal(0, music.Reads);   // not even asked

        var talk = new FakeTab("www.youtube.com", "bbbbbbbbbbb", Song(2, 120), category: "Education");
        var on = new SongListener(() => library, () => true, Inline);
        await TickFor(on, [talk], DateTime.UtcNow, 20);
        Assert.False(talk.Ear);
        await on.Work;
        Assert.Equal(0, library.Count);
    }

    [Fact]
    public async Task TheSongChangingEndsTheOneBeingLearned()
    {
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 200));
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [tab], DateTime.UtcNow, 16);   // 37.5 s heard, 30 kept
        tab.VideoId = "ccccccccccc";
        t = await TickFor(ear, [tab], t, 1);
        await ear.Work;
        Assert.Equal(37.5, library.SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.Equal("youtube:ccccccccccc", ear.Learning?.Info.Key);
    }

    [Fact]
    public async Task TheLoudestNewestTabIsTheOneListenedTo()
    {
        var library = new SongLibrary(_folder);
        var older = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120)) { SoundStartedUtc = DateTime.UtcNow.AddMinutes(-5) };
        var newer = new FakeTab("www.youtube.com", "bbbbbbbbbbb", Song(2, 120)) { SoundStartedUtc = DateTime.UtcNow };
        var silent = new FakeTab("www.youtube.com", "ccccccccccc", Song(3, 120)) { IsPlayingAudio = false, SoundStartedUtc = DateTime.UtcNow.AddMinutes(1) };
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [older, newer, silent], DateTime.UtcNow, 3);
        Assert.Equal(0, older.Reads);
        Assert.Equal(0, silent.Reads);
        Assert.True(newer.Ear);
        // It stops: the older one is listened to, and the newer's listener is stopped.
        newer.IsPlayingAudio = false;
        await TickFor(ear, [older, newer, silent], t, 2);
        Assert.Equal(1, newer.Stops);
        Assert.Equal(2, older.Reads);
    }

    [Fact]
    public async Task ATickWaitsItsTurn()
    {
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120));
        var ear = new SongListener(() => library, () => true, Inline);
        var t = DateTime.UtcNow;
        await ear.Tick([tab], t);
        await ear.Tick([tab], t + SongListener.Every - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, tab.Reads);
        await ear.Tick([tab], t + TimeSpan.FromMilliseconds(1), force: true);
        Assert.Equal(2, tab.Reads);
    }

    [Fact]
    public async Task WhatSongIsPlayingUnderTalkIsNamed()
    {
        var library = new SongLibrary(_folder);
        var songA = Song(1, 90);
        var songB = Song(2, 90);
        library.Put(Info("aaaaaaaaaaa", "A"), 90, AudioFingerprint.Landmarks(songA), DateTime.UtcNow);
        library.Put(Info("bbbbbbbbbbb", "B"), 90, AudioFingerprint.Landmarks(songB), DateTime.UtcNow);

        // A video that is not music, with song B under its talk, never listened to until asked.
        var video = new FakeTab("www.youtube.com", "vvvvvvvvvvv", WithNoise(songB.AsSpan(20 * Rate, 40 * Rate), 3, 1.0), category: "Entertainment");
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [video], DateTime.UtcNow, 2);
        Assert.False(video.Ear);

        var asking = ear.IdentifyAsync(video, t);
        for (int i = 0; i < 16 && !asking.IsCompleted; i++)
        {
            t = await TickFor(ear, [video], t, 1);
            // A weak match waits for the next clip: let the question go round.
            for (int spin = 0; spin < 2000 && !asking.IsCompleted && !ear.Asking; spin++)
                await Task.Delay(1);
        }
        var found = await asking;
        Assert.NotNull(found);
        Assert.Equal("B", found.Song?.Title);
        Assert.Equal(2, found.Known);
        Assert.Equal(new SongAnswer("B", "Band", false) { Artist = "Band", Source = "Library guess", Query = "B Band" }, SongAnswer.Of(found, growing: true));
    }

    [Fact]
    public async Task AsTheSongBeingLearnedPlaysTheAnswerComesAtOnce()
    {
        var library = new SongLibrary(_folder);
        var song = Song(1, 120);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", song);
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [tab], DateTime.UtcNow, 14);   // 32.5 s heard and kept
        await ear.Work;
        int reads = tab.Reads;
        var found = await ear.IdentifyAsync(tab, t + TimeSpan.FromSeconds(1));
        Assert.Equal(reads, tab.Reads);   // nothing more was asked of the page
        Assert.Equal("Song aaaaaaaaaaa", found?.Song?.Title);
    }

    [Fact]
    public async Task AudioHeardOnThePageBeforeIsNotTheAnswer()
    {
        // Measured live: asked right after the tab went from a song to a talk, the answer was
        // the song, from audio heard on the page before.
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120));
        var ear = new SongListener(() => library, () => true, Inline, keepListening: TimeSpan.Zero);
        var t = await TickFor(ear, [tab], DateTime.UtcNow, 14);
        await ear.Work;
        Assert.Equal(1, library.Count);

        tab.Url = "http://127.0.0.1/talk";
        tab.Audio = Song(7, 60);
        tab.At = 0;
        int reads = tab.Reads;
        var asking = ear.IdentifyAsync(tab, t + TimeSpan.FromSeconds(1));
        for (int i = 0; i < 10 && !asking.IsCompleted; i++)
            t = await TickFor(ear, [tab], t, 1);
        var found = await asking;
        Assert.True(tab.Reads > reads, "listened to the page as it is now");
        Assert.NotNull(found);
        Assert.Null(found.Song);

        // A new listener on the same address (the page reloaded) is a new page too. Asked once
        // first, since a page that is not a song is only heard while a question is open.
        var again = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120), category: "Entertainment");
        var ear2 = new SongListener(() => library, () => true, Inline, keepListening: TimeSpan.Zero);
        var earlier = ear2.IdentifyAsync(again, t);
        for (int i = 0; i < 10 && !earlier.IsCompleted; i++)
            t = await TickFor(ear2, [again], t, 1);
        Assert.Equal("Song aaaaaaaaaaa", (await earlier)?.Song?.Title);
        again.EarName = "ear2";
        again.Audio = Song(8, 60);
        again.At = 0;
        t = await TickFor(ear2, [again], t, 1);
        var second = ear2.IdentifyAsync(again, t + TimeSpan.FromSeconds(1));
        for (int i = 0; i < 10 && !second.IsCompleted; i++)
            t = await TickFor(ear2, [again], t, 1);
        Assert.Null((await second)?.Song);
    }

    [Fact]
    public async Task OnlyYouTubesOwnSitesAreReadUnasked()
    {
        var library = new SongLibrary(_folder);
        var elsewhere = new FakeTab("open.spotify.com", "aaaaaaaaaaa", Song(1, 120));
        var ear = new SongListener(() => library, () => true, Inline);
        await TickFor(ear, [elsewhere], DateTime.UtcNow, 6);
        Assert.Equal(0, elsewhere.Reads);

        // A page that says it is YouTube from an address that is not: read, never learned.
        var pretending = new FakeTab("www.youtube.com", "bbbbbbbbbbb", Song(2, 120)) { PageHost = "music.youtube.com" };
        var ear2 = new SongListener(() => library, () => true, Inline);
        await TickFor(ear2, [pretending], DateTime.UtcNow, 20);
        Assert.False(pretending.Ear);
        await ear2.Work;
        Assert.Equal(0, library.Count);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=kJQP7kiw5Fk", "www.youtube.com")]
    [InlineData("https://music.youtube.com/watch?v=kJQP7kiw5Fk", "music.youtube.com")]
    [InlineData("https://M.YouTube.com/watch?v=x", "m.youtube.com")]
    [InlineData("https://youtube.com/", "youtube.com")]
    [InlineData("http://www.youtube.com/watch?v=x", null)]
    [InlineData("https://www.youtube.com.evil.example/watch?v=x", null)]
    [InlineData("https://evil.example/www.youtube.com", null)]
    [InlineData("https://gaming.youtube.com/", null)]
    [InlineData("about:blank", null)]
    [InlineData("not a url", null)]
    public void TheSongSitesAreReadFromTheTabsOwnAddress(string url, string? site)
        => Assert.Equal(site, SongPage.SongSiteOf(url));

    [Fact]
    public async Task AudioTakenWhileThePageMovedOnIsDropped()
    {
        var library = new SongLibrary(_folder);
        var tab = new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(1, 120));
        var ear = new SongListener(() => library, () => true, Inline);
        var t = await TickFor(ear, [tab], DateTime.UtcNow, 6);
        double before = ear.Learning!.Seconds;
        // The address changes while the page is being asked.
        tab.OnHear = () => { tab.Url = "https://www.youtube.com/watch?v=ccccccccccc"; tab.OnHear = null; };
        t = await TickFor(ear, [tab], t, 1);
        Assert.Equal(before, ear.Learning!.Seconds);
        t = await TickFor(ear, [tab], t, 1);
        Assert.True(ear.Learning!.Seconds > before);
    }

    [Fact]
    public async Task TheIndexIsLetGoAFewMinutesAfterAQuestion()
    {
        var library = new SongLibrary(_folder);
        var song = Song(1, 120);
        library.Put(Info("aaaaaaaaaaa", "A"), 120, AudioFingerprint.Landmarks(song), DateTime.UtcNow);
        var tab = new FakeTab("www.youtube.com", "vvvvvvvvvvv", song, category: "Entertainment");
        var ear = new SongListener(() => library, () => true, Inline);
        var t = DateTime.UtcNow;
        var asking = ear.IdentifyAsync(tab, t);
        for (int i = 0; i < 10 && !asking.IsCompleted; i++)
        {
            t = await TickFor(ear, [tab], t, 1);
            // The answer is worked out off this thread: no more of the clock goes by than it took.
            for (int spin = 0; spin < 2000 && !asking.IsCompleted && !ear.Asking; spin++)
                await Task.Delay(1);
        }
        Assert.NotNull(await asking);
        Assert.True(library.HoldsIndex);
        await ear.Tick([tab], t + SongLibrary.IndexKept - TimeSpan.FromSeconds(10));
        Assert.True(library.HoldsIndex);
        await ear.Tick([tab], t + SongLibrary.IndexKept + SongListener.Every + TimeSpan.FromSeconds(1));
        Assert.False(library.HoldsIndex);
    }

    [Fact]
    public async Task ASecondQuestionAboutAnotherTabEndsTheFirstAndOneAboutTheSameTabSharesIt()
    {
        var library = new SongLibrary(_folder);
        var songB = Song(2, 90);
        library.Put(Info("bbbbbbbbbbb", "B"), 90, AudioFingerprint.Landmarks(songB), DateTime.UtcNow);
        var first = new FakeTab("example.com", "", Song(3, 60));
        var second = new FakeTab("example.org", "", songB.AsSpan(10 * Rate).ToArray()) { SoundStartedUtc = DateTime.UtcNow.AddMinutes(1) };
        var ear = new SongListener(() => library, () => true, Inline);
        var t = DateTime.UtcNow;
        var one = ear.IdentifyAsync(first, t);
        var two = ear.IdentifyAsync(second, t);
        var three = ear.IdentifyAsync(second, t);
        Assert.Null(await one);
        for (int i = 0; i < 10 && !(two.IsCompleted && three.IsCompleted); i++)
            t = await TickFor(ear, [first, second], t, 1);
        Assert.Equal("B", (await two)?.Song?.Title);
        Assert.Equal("B", (await three)?.Song?.Title);
    }

    [Fact]
    public void ASongBeingReadForAQuestionCanStillBeLearnedOver()
    {
        var library = new SongLibrary(_folder);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, AudioFingerprint.Landmarks(Song(1, 30)), DateTime.UtcNow);
        string file = Directory.GetFiles(_folder, "*.fp").Single();
        // As the index build holds it.
        using (var reading = SongLibrary.OpenShared(file))
        {
            Assert.True(library.Put(Info("aaaaaaaaaaa", "A"), 60, AudioFingerprint.Landmarks(Song(1, 60)), DateTime.UtcNow));
        }
        Assert.Equal(60, new SongLibrary(_folder).SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.Single(Directory.GetFiles(_folder, "*.fp"));   // the old one went once it was let go
    }

    [Fact]
    public void AListThatCannotBeWrittenLeavesEverythingAsItWas()
    {
        var library = new SongLibrary(_folder);
        var a = Song(1, 40);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, AudioFingerprint.Landmarks(a), DateTime.UtcNow);
        // Settings.WriteAtomically may leave its own staging file; the songs' files are what count.
        var filesBefore = Directory.GetFiles(_folder, "*.fp").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        string list = Path.Combine(_folder, "songs.json");
        string listBefore = File.ReadAllText(list);
        using (new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => library.Put(Info("aaaaaaaaaaa", "A"), 40, AudioFingerprint.Landmarks(a), DateTime.UtcNow));
            Assert.ThrowsAny<IOException>(() => library.Put(Info("bbbbbbbbbbb", "B"), 30, AudioFingerprint.Landmarks(Song(2, 30)), DateTime.UtcNow));
        }
        Assert.Equal(30, library.SecondsOf("youtube:aaaaaaaaaaa"));
        Assert.Equal(0, library.SecondsOf("youtube:bbbbbbbbbbb"));
        Assert.Equal(listBefore, File.ReadAllText(list));
        Assert.Equal(filesBefore, Directory.GetFiles(_folder, "*.fp").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray());
        Assert.Empty(Directory.GetFiles(_folder, "*.fp.tmp"));
        // And it still answers, and learns once the list can be written.
        Assert.Equal("A", library.Identify(a.AsSpan(5 * Rate, 10 * Rate), DateTime.UtcNow).Song?.Title);
        Assert.True(library.Put(Info("aaaaaaaaaaa", "A"), 40, AudioFingerprint.Landmarks(a), DateTime.UtcNow));
    }

    [Fact]
    public void ASongWhoseFileGoesWhileTheIndexIsBuiltIsLeftOutAndTheRestAnswer()
    {
        var library = new SongLibrary(_folder);
        var a = Song(1, 30);
        var b = Song(2, 30);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, AudioFingerprint.Landmarks(a), DateTime.UtcNow);
        library.Put(Info("bbbbbbbbbbb", "B"), 30, AudioFingerprint.Landmarks(b), DateTime.UtcNow);
        int idOfA = library.Songs.Single(s => s.Title == "A").Id;
        library.AfterSizing = () => File.Delete(Path.Combine(_folder, idOfA + ".fp"));
        var answer = library.Identify(b.AsSpan(5 * Rate, 10 * Rate), DateTime.UtcNow);
        Assert.Equal("B", answer.Song?.Title);
        Assert.Equal(1, answer.Known);
        Assert.Null(library.Identify(a.AsSpan(5 * Rate, 10 * Rate), DateTime.UtcNow).Song);
    }

    [Fact]
    public void FilesTheListDoesNotNameAreTidiedAtStartAndNothingElse()
    {
        var library = new SongLibrary(_folder);
        library.Put(Info("aaaaaaaaaaa", "A"), 30, AudioFingerprint.Landmarks(Song(1, 30)), DateTime.UtcNow);
        string kept = Path.GetFileName(Directory.GetFiles(_folder, "*.fp").Single());
        File.WriteAllText(Path.Combine(_folder, "77.fp"), "orphan");
        File.WriteAllText(Path.Combine(_folder, "5.fp.tmp"), "half written");
        File.WriteAllText(Path.Combine(_folder, "notes.txt"), "the person's");
        File.WriteAllText(Path.Combine(_folder, "x77.fp"), "not one of ours");
        _ = new SongLibrary(_folder);
        Assert.Equal([kept, "notes.txt", "songs.json", "x77.fp"], Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray());

        // Nothing is tidied when the list could not be read: it may name them all.
        File.WriteAllText(Path.Combine(_folder, "songs.json"), "{ broken");
        File.WriteAllText(Path.Combine(_folder, "78.fp"), "orphan?");
        _ = new SongLibrary(_folder);
        Assert.True(File.Exists(Path.Combine(_folder, "78.fp")));
        Assert.True(File.Exists(Path.Combine(_folder, kept)));
    }

    [Fact]
    public async Task ATabThatCannotBeHeardIsSaidSo()
    {
        var library = new SongLibrary(_folder);
        var paused = new FakeTab("example.com", "", Song(1, 60)) { IsPlayingAudio = false };
        var ear = new SongListener(() => library, () => true, Inline);
        var t = DateTime.UtcNow;
        var asking = ear.IdentifyAsync(paused, t);
        while (!asking.IsCompleted && t < DateTime.UtcNow + SongListener.ListenAtMost + TimeSpan.FromSeconds(10))
            t = await TickFor(ear, [paused], t, 1);
        Assert.Null(await asking);
        Assert.Equal(new SongAnswer("Could not hear that tab", "It needs to be playing, with sound.", false), SongAnswer.Of(null, true));
    }

    [Fact]
    public void TheAnswerSaysWhatGergurKnows()
    {
        var song = new LearnedSong(1, "youtube:a", "Song", "", "youtube.com", DateTime.UtcNow, 30);
        Assert.Equal(new SongAnswer("Song", "youtube.com", false) { Source = "Library guess", Query = "Song" }, SongAnswer.Of(new Identification(song, 40, 2, 3), true));
        Assert.Equal("By Shazam", SongAnswer.Of(new Identification(song, 1000, 0, 0) { ByShazam = true }, true).Source);
        Assert.Equal("From the page's title", SongAnswer.Of(new Identification(song, 0, 0, 0) { FromPage = true }, true).Source);
        Assert.Null(SongAnswer.Of(new Identification(null, 0, 0, 0) { ByShazam = true }, true).Query);
        Assert.Equal("By Shazam, heard on youtube.com", SongAnswer.SourceLine("By Shazam", "Heard on youtube.com"));
        Assert.Equal("Heard on x", SongAnswer.SourceLine("", "Heard on x"));
        Assert.Equal("https://www.youtube.com/results?search_query=Get%20Lucky%20Daft%20Punk%20%26%20co", SongAnswer.YouTubeSearch("Get Lucky Daft Punk & co"));
        Assert.Equal("Its song library is still filling up.", SongAnswer.Of(new Identification(null, 0, 0, 0), true).Detail);
        Assert.Equal("Its song library is off in the settings.", SongAnswer.Of(new Identification(null, 0, 0, 0), false).Detail);
        Assert.Equal("Checked 1 song; more are being added.", SongAnswer.Of(new Identification(null, 4, 2, 1), true).Detail);
        Assert.Equal("Checked 4,812 songs.", SongAnswer.Of(new Identification(null, 4, 2, 4812), false).Detail);
        Assert.Equal("Could not find this song", SongAnswer.Of(new Identification(null, 4, 2, 12), false).Headline);
        Assert.True(SongAnswer.Listening.Busy);
    }

    [Fact]
    public void TheSongButtonListensToWhateverPlaysInThePersonsWindows()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "UI", "MainForm.cs"));
        // A button of its own on the toolbar, beside the phone drop, in every window.
        Assert.Contains("[_menuButton, _profileButton, _agentsButton, _phoneButton, _songButton, .. price, _bookmarkButton, _downloadsButton]", source);
        Assert.Contains("[_menuButton, _profileButton, _phoneButton, _songButton, .. price, _bookmarkButton, _downloadsButton]", source);
        Assert.Contains("_songButton.Click += (_, _) => ToggleSongPanel();", source);
        // Opening the panel listens; the tab is whichever of the person's tabs makes sound, any site.
        int toggle = source.IndexOf("private void ToggleSongPanel()", StringComparison.Ordinal);
        int listens = source.IndexOf("_ = ListenForSongAsync();", toggle, StringComparison.Ordinal);
        Assert.True(toggle > 0 && listens > toggle && listens < source.IndexOf("private static Tab? PlayingTab", StringComparison.Ordinal));
        Assert.Contains("=> PersonTabs(session).Where(t => t.IsPlayingAudio).MaxBy(t => t.SoundStartedUtc ?? DateTime.MinValue);", source);
        Assert.Contains("panel.SetAnswer(SongAnswer.NothingPlaying, \"\");", source);
        // Every other panel closes it, as it closes them, and a download does not open over it.
        Assert.Equal(8, System.Text.RegularExpressions.Regex.Matches(source, @"_songPanel\?\.Dismiss\(\);").Count);
        Assert.Contains("|| _songPanel is { Visible: true } ||", source);
        // The busy flag is set and cleared around everything that can throw, so a failure never
        // leaves the button doing nothing for good.
        int listen = source.IndexOf("private async Task ListenForSongAsync()", StringComparison.Ordinal);
        int set = source.IndexOf("_identifying = true;", listen, StringComparison.Ordinal);
        int open = source.IndexOf("try", set, StringComparison.Ordinal);
        int playing = source.IndexOf("PlayingTab(session)", listen, StringComparison.Ordinal);
        int reset = source.IndexOf("_identifying = false;", listen, StringComparison.Ordinal);
        int fin = source.IndexOf("finally", listen, StringComparison.Ordinal);
        Assert.True(set > listen && open > set && playing > open && fin > playing && reset > fin,
            "_identifying is set first, then the try, and reset in its finally");
    }

    [Fact]
    public void ListeningPulsesAndOnlyWhileItListens()
    {
        // Rings go out from the microphone, strongest as they leave it, a second half a beat behind.
        Assert.Equal(0.0, SongPulse.Phase(0));
        Assert.Equal(0.5, SongPulse.Phase(SongPulse.BeatMs / 2));
        Assert.Equal(0.0, SongPulse.Phase(SongPulse.BeatMs * 3));
        Assert.Equal(0.5, SongPulse.Phase(0, ring: 1));
        Assert.Equal(170, SongPulse.Alpha(0));
        Assert.Equal(0, SongPulse.Alpha(1));
        Assert.True(SongPulse.Alpha(0.25) > SongPulse.Alpha(0.75));

        // The toolbar microphone: lit at the start of a beat, half way to plain at its middle, never plain.
        var lit = Color.FromArgb(200, 40, 60);
        var plain = Color.FromArgb(240, 240, 240);
        Assert.Equal(lit, SongPulse.ButtonColor(0, lit, plain));
        Assert.Equal(Color.FromArgb(220, 140, 150), SongPulse.ButtonColor(SongPulse.BeatMs / 2, lit, plain));

        Assert.True(SongPulse.Runs(visible: true, busy: true, motion: true));
        Assert.False(SongPulse.Runs(visible: false, busy: true, motion: true));
        Assert.False(SongPulse.Runs(visible: true, busy: false, motion: true));
        Assert.False(SongPulse.Runs(visible: true, busy: true, motion: false));

        // Taken down, the panel stops drawing but nothing it was given is lost; an answer stops the rings.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var panel = new SongFlyout(() => { }, _ => { });
                Assert.False(panel.Pulsing);   // never shown
                panel.SetAnswer(new SongAnswer("Despacito", "Luis Fonsi", false), "Heard on tiktok.com");
                Assert.False(panel.Pulsing);
                Assert.Equal("Despacito", panel.Answer.Headline);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void ClosingTheSongPanelNeitherStopsNorRestartsAListen()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "UI", "MainForm.cs"));
        int toggle = source.IndexOf("private void ToggleSongPanel()", StringComparison.Ordinal);
        int end = source.IndexOf("private bool SongAnswerWaiting", toggle, StringComparison.Ordinal);
        string body = source[toggle..end];
        // Opening while it listens shows it listening and asks nothing new (ListenForSongAsync returns while _identifying).
        Assert.Contains("if (!_identifying && !answerWaiting)", body, StringComparison.Ordinal);
        // An answer that came with the panel down is shown, not thrown away by listening again.
        Assert.Contains("if (!answerWaiting)\n            _ = ListenForSongAsync();", body.Replace("\r", ""), StringComparison.Ordinal);
        // Taking the panel down touches no listen.
        Assert.DoesNotContain("Cancel", body, StringComparison.Ordinal);
        int listen = source.IndexOf("private async Task ListenForSongAsync()", StringComparison.Ordinal);
        Assert.Contains("SongAnswerWaiting = true;", source[listen..], StringComparison.Ordinal);
    }

    [Fact]
    public void TheSongPanelShowsWhatItIsDoing()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                int asked = 0;
                using var panel = new SongFlyout(() => asked++, _ => { });
                Assert.Equal(SongAnswer.Listening, panel.Answer);
                panel.SetAnswer(SongAnswer.NothingPlaying, "");
                Assert.Equal("Nothing is playing in Gergur", panel.Answer.Headline);
                panel.SetAnswer(new SongAnswer("Despacito", "Luis Fonsi", false), "Heard on tiktok.com");
                Assert.Equal("Heard on tiktok.com", panel.Where);
                Assert.Equal("What song is this?", panel.AccessibleName);

                // Listen again waits while it is listening, and asks once it has answered.
                panel.SetAnswer(SongAnswer.Listening, "To the tab playing on youtube.com");
                panel.Relayout(keepPlace: false);
                var busy = Assert.Single(panel.Spots);
                Assert.Equal("Listen again", busy.Spoken);
                Assert.False(busy.Enabled);
                panel.RunSpot(busy);
                Assert.Equal(0, asked);
                panel.SetAnswer(SongAnswer.NothingPlaying, "");
                panel.Relayout(keepPlace: false);
                var ready = Assert.Single(panel.Spots);
                Assert.True(ready.Enabled);
                Assert.True(ready.KeepOpen);
                panel.RunSpot(ready);
                Assert.Equal(1, asked);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void TheWindowsTickTheListenerWhetherOrNotTheyAreSeen()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "UI", "MainForm.cs"));
        int tick = source.IndexOf("session.Songs.Tick(PersonTabs(session)", StringComparison.Ordinal);
        int seen = source.IndexOf("if (!Visible || WindowState == FormWindowState.Minimized)", StringComparison.Ordinal);
        int agent = source.IndexOf("if (_session is not { } session || _closing || IsDisposed || _openedByAgent)", StringComparison.Ordinal);
        Assert.True(agent >= 0 && tick > agent && seen > tick, "the listener is ticked after the agent-window check and before the visibility one");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    // Shazam, through SongRec (Music/Shazam.cs): asked first, the library only its stand-in.

    private sealed class FakeShazam(Func<short[], ShazamAnswer?> answer, bool ready = true) : ISongService
    {
        public List<int> Asked { get; } = [];
        public bool Ready => ready;

        public Task<ShazamAnswer?> RecognizeAsync(short[] samples, int rate)
        {
            Asked.Add(samples.Length);
            return Task.FromResult(answer(samples));
        }
    }

    private static async Task<Identification?> AskUntilDone(SongListener ear, FakeTab tab)
    {
        var t = DateTime.UtcNow;
        var asking = ear.IdentifyAsync(tab, t);
        for (int i = 0; i < 80 && !asking.IsCompleted; i++)
        {
            t = await TickFor(ear, [tab], t, 1);
            // The question carries on off this thread: let it set up its next clip before the
            // next tick, or the ticks run past its two minutes before it looks again.
            await Task.Delay(10);
        }
        return await asking;
    }

    [Fact]
    public async Task ShazamNamesTheSongFromTenSecondsOfIt()
    {
        var library = new SongLibrary(_folder);
        var shazam = new FakeShazam(_ => new ShazamAnswer("Get Lucky", "Daft Punk"));
        var tab = new FakeTab("www.example.com", "", Song(3, 60), category: "Entertainment");
        var ear = new SongListener(() => library, () => true, Inline, service: shazam);
        var found = await AskUntilDone(ear, tab);
        Assert.Equal("Get Lucky", found?.Song?.Title);
        Assert.Equal("Daft Punk", found!.Song!.Artist);
        Assert.True(found.ByShazam);
        Assert.Equal([(int)(SongListener.ClipSeconds * AudioFingerprint.SampleRate)], shazam.Asked);
        Assert.Equal("Get Lucky", SongAnswer.Of(found, true).Headline);
    }

    [Fact]
    public async Task AYouTubeSongPageIsListenedToWhileShazamCanBeAskedWithItsOwnNameToFallBackOn()
    {
        // The page's title is not trusted over Shazam (the person found such answers wrong).
        var library = new SongLibrary(_folder);
        var shazam = new FakeShazam(_ => new ShazamAnswer("Real Song", "Real Band"));
        var ear = new SongListener(() => library, () => true, Inline, service: shazam);
        var found = await AskUntilDone(ear, new FakeTab("www.youtube.com", "aaaaaaaaaaa", Song(6, 150)));
        Assert.True(found!.ByShazam);
        Assert.Equal("Real Song", found.Song!.Title);

        // Shazam does not know it: the page's own name, said to be that.
        var never = new FakeShazam(_ => new ShazamAnswer(null, null));
        var ear2 = new SongListener(() => library, () => true, Inline, service: never);
        var page = await AskUntilDone(ear2, new FakeTab("www.youtube.com", "bbbbbbbbbbb", Song(7, 150)));
        Assert.NotEmpty(never.Asked);
        Assert.True(page!.FromPage);
        Assert.NotNull(page.Song);
        Assert.Equal("From the page's title", SongAnswer.Of(page, true).Source);

        // Shazam cannot be asked: the page's name at once, not a library guess.
        var failing = new FakeShazam(_ => null);
        var ear3 = new SongListener(() => library, () => true, Inline, service: failing);
        var fallback = await AskUntilDone(ear3, new FakeTab("www.youtube.com", "ccccccccccc", Song(8, 150)));
        Assert.Single(failing.Asked);
        Assert.True(fallback!.FromPage);
    }

    [Fact]
    public async Task APlaylistThatMovesOnMidQuestionIsNotNamedFromTheNextSongsPage()
    {
        var library = new SongLibrary(_folder);
        var never = new FakeShazam(_ => new ShazamAnswer(null, null));
        var ear = new SongListener(() => library, () => true, Inline, service: never);
        var tab = new FakeTab("www.youtube.com", "ddddddddddd", Song(9, 150));
        int hears = 0;
        tab.OnHear = () =>
        {
            if (++hears == 6)
            {
                tab.Url = "https://www.youtube.com/watch?v=eeeeeeeeeee";
                tab.VideoId = "eeeeeeeeeee";
            }
        };
        var found = await AskUntilDone(ear, tab);
        Assert.True(hears >= 6);
        Assert.False(found?.FromPage ?? false);
        Assert.Null(found?.Song);
    }

    [Fact]
    public void TheSongsNamedAreKeptNewestFirstAcrossARestart()
    {
        string path = Path.Combine(_folder, "songs", "heard.json");
        var at = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var history = new SongHistory(path);
        Assert.Empty(history.Songs);
        history.Add(new HeardSong("Get Lucky", "Daft Punk", "By Shazam", "youtube.com", at));
        history.Add(new HeardSong("Despacito", "Luis Fonsi", "By Shazam", "tiktok.com", at.AddMinutes(5)));
        // The same song again moves to the top, not listed twice (a live cut is the same song).
        history.Add(new HeardSong("Get Lucky (Live)", "Daft Punk", "By Shazam", "youtube.com", at.AddMinutes(9)));
        Assert.Equal(["Get Lucky (Live)", "Despacito"], history.Songs.Select(s => s.Title));

        var again = new SongHistory(path);
        Assert.Equal(["Get Lucky (Live)", "Despacito"], again.Songs.Select(s => s.Title));
        Assert.Equal("tiktok.com", again.Songs[1].Site);

        for (int i = 0; i < SongHistory.Most + 5; i++)
            again.Add(new HeardSong("Song " + i, "Band " + i, "By Shazam", "", at.AddMinutes(10 + i)));
        Assert.Equal(SongHistory.Most, again.Songs.Count);
        Assert.Equal("Song " + (SongHistory.Most + 4), again.Songs[0].Title);

        again.Clear();
        Assert.Empty(new SongHistory(path).Songs);
    }

    [Fact]
    public void AnUnreadableSongHistoryIsNeverWrittenOver()
    {
        string path = Path.Combine(_folder, "songs", "heard.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        var history = new SongHistory(path);
        history.Add(new HeardSong("A", "B", "By Shazam", "", DateTime.UtcNow));
        Assert.True(history.Unreadable);
        Assert.Equal("{ not json", File.ReadAllText(path));
        // What was added stays for this run, unsaved.
        Assert.Equal("A", Assert.Single(history.Songs).Title);
        File.WriteAllText(path, "[null]");
        Assert.True(new SongHistory(path).Unreadable);
        File.WriteAllText(path, "[{\"Title\": \"a\"}]");
        Assert.True(new SongHistory(path).Unreadable);
        File.WriteAllText(path, "");
        Assert.False(new SongHistory(path).Unreadable);
    }

    [Fact]
    public void ASongWithNoArtistIsKeptWithoutOneAndNotListedUnderItself()
    {
        // The answer shows the site where there is no artist; the history keeps the artist, empty.
        var song = new LearnedSong(0, "x", "Untitled Groove", "", "youtube.com", DateTime.UtcNow, 0);
        var shown = SongAnswer.Of(new Identification(song, 0, 0, 0) { FromPage = true }, true);
        Assert.Equal("youtube.com", shown.Detail);
        Assert.Equal("", shown.Artist);
        Assert.Equal("Untitled Groove", shown.Query);
        HeardSong[] history = [new("Untitled Groove", "", "From the page's title", "youtube.com", DateTime.UtcNow), new("Other", "Band", "By Shazam", "", DateTime.UtcNow)];
        Assert.Equal(["Other"], SongAnswer.RecentRows(history, shown, 5).Select(s => s.Title));

        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string form = File.ReadAllText(Path.Combine(root, "src", "Gergur", "UI", "MainForm.cs"));
        // A pin only: the song kept is the named one's own artist, and the panel is given the list.
        Assert.Contains("session.SongHistory.Add(new Music.HeardSong(named.Title, named.Artist, answer.Source, site, DateTime.UtcNow));", form);
        Assert.Contains("panel.SetHistory(session.SongHistory.Songs);", form);
        Assert.Contains("s.SongHistory.Clear();", form);
    }

    [Fact]
    public void ThePanelListsEarlierSongsButNotTheOneShown()
    {
        var at = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        HeardSong[] history =
        [
            new("Get Lucky", "Daft Punk", "By Shazam", "", at),
            new("Despacito", "Luis Fonsi", "By Shazam", "", at.AddMinutes(-3)),
            new("One", "U2", "By Shazam", "", at.AddMinutes(-9)),
        ];
        var shown = new SongAnswer("Get Lucky", "Daft Punk", false) { Artist = "Daft Punk", Source = "By Shazam", Query = "Get Lucky Daft Punk" };
        Assert.Equal(["Despacito", "One"], SongAnswer.RecentRows(history, shown, 5).Select(s => s.Title));
        Assert.Equal(["Get Lucky"], SongAnswer.RecentRows(history, SongAnswer.Listening, 1).Select(s => s.Title));

        Assert.Equal("just now", SongAnswer.Ago(at, at.AddSeconds(20)));
        Assert.Equal("5 min ago", SongAnswer.Ago(at, at.AddMinutes(5)));
        Assert.Equal("3 h ago", SongAnswer.Ago(at, at.AddHours(3)));
        Assert.Equal("yesterday", SongAnswer.Ago(at, at.AddHours(30)));
        Assert.Equal(at.ToLocalTime().ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture), SongAnswer.Ago(at, at.AddDays(4)));

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string? opened = null;
                bool cleared = false;
                using var panel = new SongFlyout(() => { }, q => opened = q, () => cleared = true);
                panel.CreateControl();
                _ = panel.Handle;
                panel.SetHistory(history);
                panel.SetAnswer(shown, "");
                panel.Relayout(keepPlace: false);
                Assert.Equal(["Despacito", "One"], panel.Listed.Select(s => s.Title));
                panel.Spots.Single(s => s.Spoken == "Despacito by Luis Fonsi").Run!();
                Assert.Equal("Despacito Luis Fonsi", opened);
                // Two clicks: the first only asks.
                panel.Spots.Single(s => s.Spoken == "Clear").Run!();
                Assert.False(cleared);
                panel.Spots.Single(s => s.Spoken == "Clear all?").Run!();
                Assert.True(cleared);
                panel.SetHistory([]);
                panel.Relayout(keepPlace: false);
                Assert.Empty(panel.Listed);
                Assert.DoesNotContain(panel.Spots, s => s.Spoken == "Clear");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void FindOnYouTubeIsOfferedOnlyForASongNamed()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string? opened = null;
                using var panel = new SongFlyout(() => { }, q => opened = q);
                panel.CreateControl();
                _ = panel.Handle;
                panel.SetAnswer(new SongAnswer("Get Lucky", "Daft Punk", false) { Source = "By Shazam", Query = "Get Lucky Daft Punk" }, "");
                panel.Relayout(keepPlace: false);
                var spot = Assert.Single(panel.Spots, s => s.Spoken == "Find on YouTube");
                spot.Run!();
                Assert.Equal("Get Lucky Daft Punk", opened);
                Assert.Contains(panel.Spots, s => s.Spoken == "Listen again");

                panel.SetAnswer(SongAnswer.Listening, "");
                panel.Relayout(keepPlace: false);
                Assert.DoesNotContain(panel.Spots, s => s.Spoken == "Find on YouTube");
                panel.SetAnswer(new SongAnswer("Could not find this song", "Shazam did not know it.", false), "");
                panel.Relayout(keepPlace: false);
                Assert.DoesNotContain(panel.Spots, s => s.Spoken == "Find on YouTube");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
        // A cut never leaves half a character.
        string emoji = new string('a', 199) + "🎵";
        Assert.DoesNotContain("%EF%BF%BD", SongAnswer.YouTubeSearch(emoji));
    }

    [Fact]
    public async Task NotKnownToShazamItListensOnThenSaysSo()
    {
        var library = new SongLibrary(_folder);
        int asked = 0;
        var shazam = new FakeShazam(_ => ++asked < 3 ? new ShazamAnswer(null, null) : new ShazamAnswer("Later Part", "Band"));
        var tab = new FakeTab("www.example.com", "", Song(3, 90), category: "Entertainment");
        var ear = new SongListener(() => library, () => true, Inline, service: shazam);
        // Not known on the first clips, known on a later one: it kept listening.
        var later = await AskUntilDone(ear, tab);
        Assert.True(later?.Song?.Title == "Later Part", $"asked {asked}, answer {later?.Song?.Title ?? "none"}, null answer {later is null}");
        Assert.Equal(3, asked);

        var never = new FakeShazam(_ => new ShazamAnswer(null, null));
        var once = new SongListener(() => library, () => true, Inline, keepListening: TimeSpan.Zero, service: never);
        var none = await AskUntilDone(once, new FakeTab("www.example.com", "", Song(4, 60), category: "Entertainment"));
        Assert.NotNull(none);
        Assert.Null(none.Song);
        Assert.True(none.ByShazam);
        Assert.Equal("Shazam did not know it.", SongAnswer.Of(none, true).Detail);
    }

    [Fact]
    public async Task WhenShazamCannotBeAskedTheLibraryAnswers()
    {
        var library = new SongLibrary(_folder);
        var song = Song(1, 90);
        library.Put(Info("aaaaaaaaaaa", "A"), 90, AudioFingerprint.Landmarks(song), DateTime.UtcNow);
        var tab = new FakeTab("www.example.com", "", song.AsSpan(20 * Rate, 40 * Rate).ToArray(), category: "Entertainment");

        // Installed and on, but failing (null): the library names it.
        var failing = new FakeShazam(_ => null);
        var found = await AskUntilDone(new SongListener(() => library, () => true, Inline, keepListening: TimeSpan.Zero, service: failing), tab);
        Assert.Equal("A", found?.Song?.Title);
        Assert.False(found!.ByShazam);
        Assert.NotEmpty(failing.Asked);

        // Not ready (off, or SongRec not installed): never asked.
        var off = new FakeShazam(_ => new ShazamAnswer("Wrong", "Wrong"), ready: false);
        var tab2 = new FakeTab("www.example.com", "", song.AsSpan(20 * Rate, 40 * Rate).ToArray(), category: "Entertainment");
        found = await AskUntilDone(new SongListener(() => library, () => true, Inline, keepListening: TimeSpan.Zero, service: off), tab2);
        Assert.Equal("A", found?.Song?.Title);
        Assert.Empty(off.Asked);
    }

    [Fact]
    public void SongRecsAnswerIsRead()
    {
        // Shapes SongRec 0.8.1 printed here on 2026-11-15: a song, and a tone Shazam did not know.
        var song = Shazam.Parse("""
            {"matches": [{"id": "1", "offset": 73.4}], "tagid": "x",
             "track": {"title": "Get Lucky", "subtitle": "Daft Punk, Pharrell Williams & Nile Rodgers", "key": "1"}}
            """);
        Assert.Equal(new ShazamAnswer("Get Lucky", "Daft Punk, Pharrell Williams & Nile Rodgers"), song);
        Assert.Equal(new ShazamAnswer(null, null), Shazam.Parse("""{"location": {}, "matches": [], "tagid": "y"}"""));
        // Anything printed around the JSON is ignored; anything else is no answer.
        Assert.Equal("Get Lucky", Shazam.Parse("note: x\n" + """{"track": {"title": "Get Lucky"}}""" + "\n")!.Title);
        Assert.Null(Shazam.Parse(""));
        Assert.Null(Shazam.Parse("error: no network"));
        Assert.Null(Shazam.Parse("{not json}"));
        Assert.Null(Shazam.Parse("""{"track": {"title": ""}}"""));
        // One printable line each.
        Assert.Equal("Title Two", Shazam.Parse("{\"track\": {\"title\": \"Title\\u0007\\nTwo\"}}")!.Title);
    }

    [Fact]
    public void TheClipIsWrittenAsAWav()
    {
        byte[] wav = Shazam.Wav([1, -1, 300], 11025);
        Assert.Equal(44 + 6, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36 + 6, BitConverter.ToInt32(wav, 4));
        Assert.Equal("WAVEfmt ", System.Text.Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(1, BitConverter.ToInt16(wav, 20));      // PCM
        Assert.Equal(1, BitConverter.ToInt16(wav, 22));      // mono
        Assert.Equal(11025, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(300, BitConverter.ToInt16(wav, 48));
    }

    [Fact]
    public async Task WithoutSongRecShazamIsNotReadyAndNothingRuns()
    {
        var missing = new Shazam(() => true, Path.Combine(_folder, "nowhere", "songrec.exe"));
        Assert.False(missing.Ready);
        Assert.Null(await missing.RecognizeAsync(new short[11025 * 10], 11025));
        Directory.CreateDirectory(_folder);
        string exe = Path.Combine(_folder, "songrec.exe");
        File.WriteAllText(exe, "");
        Assert.False(new Shazam(() => false, exe).Ready);
        Assert.True(new Shazam(() => true, exe).Ready);
        // Too short to ask about.
        Assert.Null(await new Shazam(() => true, exe).RecognizeAsync(new short[11025], 11025));
    }

    [Fact]
    public void ShazamIsTheSettingsPagesAndPausesTheCatalog()
    {
        Assert.Contains(nameof(Gergur.App.Settings.ShazamSongs), Gergur.App.SettingsPatch.DialogOnly);
        Assert.True(new Gergur.App.Settings().ShazamSongs);
        string session = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "App", "AppSession.cs"));
        Assert.Contains("new Music.SongCatalog(_songLibrary.Value, () => FillingSongLibrary,", session);
        Assert.Contains("Settings.BuildSongLibrary && !SongService.Ready", session);
    }

    // The real process handling, with batch files standing in for SongRec.

    private string Clips => Path.Combine(_folder, "clips");

    private Shazam StandIn(string body, double limitSeconds = 15)
    {
        Directory.CreateDirectory(_folder);
        string bat = Path.Combine(_folder, "songrec-" + Guid.NewGuid().ToString("N")[..8] + ".bat");
        File.WriteAllText(bat, "@echo off\r\n" + body.Replace("\n", "\r\n") + "\r\n");
        return new Shazam(() => true, bat, TimeSpan.FromSeconds(limitSeconds), Clips);
    }

    private static short[] TenSeconds => new short[AudioFingerprint.SampleRate * 10];

    private int ClipsLeft => Directory.Exists(Clips) ? Directory.GetFiles(Clips, "*.wav").Length : 0;

    [Fact]
    public async Task AStandInSongRecIsAskedAsSongRecIsAndItsClipIsGone()
    {
        // Asked with the command and a clip that exists while it runs.
        var shazam = StandIn("""
            if not "%~1"=="audio-file-to-recognized-song" exit /b 4
            if not exist "%~2" exit /b 3
            echo {"matches": [], "track": {"title": "Stub Song", "subtitle": "Stub Band"}}
            """);
        Assert.Equal(new ShazamAnswer("Stub Song", "Stub Band"), await shazam.RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
        Assert.Equal(0, ClipsLeft);
    }

    [Fact]
    public async Task AFailingSongRecIsNoAnswer()
    {
        Assert.Null(await StandIn("echo boom\nexit /b 1").RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
        // A file that is no program at all.
        Directory.CreateDirectory(_folder);
        string junk = Path.Combine(_folder, "songrec.exe");
        File.WriteAllText(junk, "not a program");
        Assert.Null(await new Shazam(() => true, junk, null, Clips).RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
        Assert.Equal(0, ClipsLeft);
    }

    [Fact]
    public async Task ASlowSongRecIsEndedAtTheLimit()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await StandIn("ping -n 30 127.0.0.1 >nul", limitSeconds: 1).RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.5, 10);
        Assert.Equal(0, ClipsLeft);
    }

    [Fact]
    public async Task OutputHeldOpenAfterSongRecHasGoneDoesNotHang()
    {
        // A program it started keeps its output open after it exits.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await StandIn("start \"\" /b ping -n 8 127.0.0.1", limitSeconds: 1).RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.5, 7);
    }

    [Fact]
    public async Task AFloodOfOutputIsCutAndRead()
    {
        // About 1.2 MB, over the 1 MB read: cut, not held whole, and no answer.
        var shazam = StandIn("for /L %%i in (1,1,15000) do @echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx");
        Assert.Null(await shazam.RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate));
    }

    [Fact]
    public async Task OldClipsLeftBehindAreSweptAtTheFirstQuestion()
    {
        Directory.CreateDirectory(Clips);
        string old = Path.Combine(Clips, "old.wav"), fresh = Path.Combine(Clips, "fresh.wav");
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TimeSpan.FromHours(2));
        await StandIn("""echo {"matches": []}""").RecognizeAsync(TenSeconds, AudioFingerprint.SampleRate);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task AQuestionAsksShazamAtMostEightTimesAndStopsOnceItFails()
    {
        var library = new SongLibrary(_folder);
        var never = new FakeShazam(_ => new ShazamAnswer(null, null));
        var ear = new SongListener(() => library, () => true, Inline, service: never);
        var none = await AskUntilDone(ear, new FakeTab("www.example.com", "", Song(4, 150), category: "Entertainment"));
        Assert.Equal(SongListener.MaxShazamAsks, never.Asked.Count);
        Assert.True(none!.ByShazam);

        var failing = new FakeShazam(_ => null);
        var ear2 = new SongListener(() => library, () => true, Inline, service: failing);
        await AskUntilDone(ear2, new FakeTab("www.example.com", "", Song(5, 150), category: "Entertainment"));
        Assert.Single(failing.Asked);
    }
}
