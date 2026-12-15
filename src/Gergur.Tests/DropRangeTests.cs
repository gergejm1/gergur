using System.Text;
using Gergur.App;
using Xunit;

namespace Gergur.Tests;

/// <summary>
/// The phone drop answering a file a part at a time, as an iPhone asks for a video: an MP4
/// sent from the PC "would not load" on the phone (2026-11-15) while the drop sent it whole
/// without trouble, because every part asked for was answered with the whole file, as
/// application/octet-stream.
/// </summary>
public sealed class DropRangeTests
{
    [Theory]
    [InlineData("bytes=0-1", 0L, 1L)]
    [InlineData("bytes=0-", 0L, 99L)]
    [InlineData("bytes=10-19", 10L, 19L)]
    [InlineData("bytes=90-500", 90L, 99L)]
    [InlineData("bytes=-10", 90L, 99L)]
    [InlineData("bytes=-500", 0L, 99L)]
    [InlineData(" BYTES=5-5 ", 5L, 5L)]
    public void OneRangeIsTheBytesAsked(string header, long start, long end)
        => Assert.Equal(new DropServer.ByteSpan(start, end, false), DropServer.ByteRange(header, 100));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items=0-1")]
    [InlineData("bytes=0-1,5-6")]
    [InlineData("bytes=5-1")]
    [InlineData("bytes=a-b")]
    [InlineData("bytes=+1-2")]
    [InlineData("bytes=1")]
    [InlineData("bytes=99999999999999999999-")]
    public void AnythingElseIsTheWholeFile(string? header)
        => Assert.Null(DropServer.ByteRange(header, 100));

    [Theory]
    [InlineData("bytes=100-")]
    [InlineData("bytes=200-300")]
    [InlineData("bytes=-0")]
    public void ARangePastTheEndCannotBeMet(string header)
        => Assert.True(DropServer.ByteRange(header, 100)!.Value.Unsatisfiable);

    [Fact]
    public void AnEmptyFileHasNoLastBytes()
        => Assert.True(DropServer.ByteRange("bytes=-5", 0)!.Value.Unsatisfiable);

    [Theory]
    [InlineData("clip.mp4", "video/mp4")]
    [InlineData("CLIP.MOV", "video/quicktime")]
    [InlineData("photo.jpeg", "image/jpeg")]
    [InlineData("memo.m4a", "audio/mp4")]
    [InlineData("setup.exe", "application/octet-stream")]
    [InlineData("noextension", "application/octet-stream")]
    public void AFileIsSentAsWhatItIs(string name, string type)
        => Assert.Equal(type, DropServer.MediaTypeFor(name));

    [Fact]
    public async Task TheRangeHeaderIsRead()
    {
        var (one, _, _) = await DropServer.ReadHeadAsync(Wire("GET /file/x?k=A HTTP/1.1\r\nHost: h\r\nRange: bytes=0-1\r\n\r\n"));
        Assert.Equal("bytes=0-1", one!.Range);
        var (none, _, _) = await DropServer.ReadHeadAsync(Wire("GET /file/x?k=A HTTP/1.1\r\nHost: h\r\n\r\n"));
        Assert.Null(none!.Range);
        // Two say nothing for sure: the whole file.
        var (two, _, _) = await DropServer.ReadHeadAsync(Wire("GET /file/x?k=A HTTP/1.1\r\nRange: bytes=0-1\r\nRange: bytes=5-6\r\n\r\n"));
        Assert.Null(two!.Range);
    }

    [Fact]
    public async Task APartIsAnsweredWith206AndOnlyThosebytes()
    {
        var (head, body) = await Send("bytes=2-5");
        Assert.StartsWith("HTTP/1.1 206 Partial Content\r\n", head);
        Assert.Contains("Content-Range: bytes 2-5/10\r\n", head);
        Assert.Contains("Content-Length: 4\r\n", head);
        Assert.Contains("Content-Type: video/mp4\r\n", head);
        Assert.Contains("Accept-Ranges: bytes\r\n", head);
        Assert.Equal("2345", body);
    }

    [Fact]
    public async Task NoRangeIsTheWholeFileAndSaysPartsCanBeAsked()
    {
        var (head, body) = await Send(null);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", head);
        Assert.Contains("Accept-Ranges: bytes\r\n", head);
        Assert.Contains("Content-Length: 10\r\n", head);
        Assert.DoesNotContain("Content-Range", head);
        Assert.Contains("Content-Disposition: attachment; filename=\"clip.mp4\"\r\n", head);
        Assert.Equal("0123456789", body);
    }

    [Fact]
    public async Task TheLastBytesAndAPartPastTheEnd()
    {
        var (_, last) = await Send("bytes=-3");
        Assert.Equal("789", last);
        var (head, body) = await Send("bytes=10-");
        Assert.StartsWith("HTTP/1.1 416 Range Not Satisfiable\r\n", head);
        Assert.Contains("Content-Range: bytes */10\r\n", head);
        Assert.Equal("", body);
    }

    [Fact]
    public async Task APartAcrossManyChunksIsExactlyThoseBytes()
    {
        // 200 KB, several copy chunks: a part starting and ending mid-chunk.
        var data = new byte[200_000];
        new Random(7).NextBytes(data);
        var (head, body) = await SendBytes(data, "clip.mp4", "bytes=65000-140001");
        Assert.Contains("Content-Range: bytes 65000-140001/200000\r\n", head);
        Assert.Contains("Content-Length: 75002\r\n", head);
        Assert.Equal(data[65000..140002], body);
        // An end past the file is cut to it.
        var (_, tail) = await SendBytes(data, "clip.mp4", "bytes=199990-999999");
        Assert.Equal(data[199990..], tail);
    }

    [Fact]
    public async Task AnEmptyFileIsAnEmptyAnswer()
    {
        var (head, body) = await SendBytes([], "empty.mp4", null);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", head);
        Assert.Contains("Content-Length: 0\r\n", head);
        Assert.Empty(body);
        var (asked, _) = await SendBytes([], "empty.mp4", "bytes=0-");
        Assert.StartsWith("HTTP/1.1 416 ", asked);
        Assert.Contains("Content-Range: bytes */0\r\n", asked);
    }

    [Fact]
    public async Task AFileNameCannotWriteAHeader()
    {
        var (head, _) = await SendBytes("x"u8.ToArray(), "evil\r\nX-Injected: 1\".mp4", null);
        Assert.DoesNotContain("\r\nX-Injected", head);
        Assert.Contains("Content-Type: video/mp4\r\n", head);
        Assert.Contains("filename=\"evilX-Injected: 1.mp4\"", head);
    }

    [Fact]
    public void TheFileRoutePassesTheRangeAndLiftsTheTotalDeadline()
    {
        string server = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Gergur", "App", "DropServer.cs"));
        Assert.Contains("await SendFile(path, item.Text, request.Range);", server);
        Assert.Matches(@"exchange\.Responded = true;\s*(//[^\n]*\n\s*)*exchange\.Deadline\?\.CancelAfter\(Timeout\.InfiniteTimeSpan\);\s*await WriteFileAsync\(stream, file, downloadName, range, StallTimeout, ct\);", server);
        Assert.Contains("exchange.Deadline = timeout;", server);
        // The key gate is before routing, for every request, ranged or not.
        Assert.True(server.IndexOf("Not paired.", StringComparison.Ordinal) < server.IndexOf("await RouteAsync(stream, request", StringComparison.Ordinal));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static Stream Wire(string raw) => new MemoryStream(Encoding.UTF8.GetBytes(raw));

    private static async Task<(string Head, byte[] Body)> SendBytes(byte[] data, string name, string? range)
    {
        string dir = Path.Combine(Path.GetTempPath(), "gergur-drop-range-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "f");
            File.WriteAllBytes(path, data);
            using var output = new MemoryStream();
            using (var file = File.OpenRead(path))
                await DropServer.WriteFileAsync(output, file, name, range, TimeSpan.FromSeconds(5), CancellationToken.None);
            byte[] all = output.ToArray();
            int split = all.AsSpan().IndexOf("\r\n\r\n"u8);
            return (Encoding.UTF8.GetString(all, 0, split + 2), all[(split + 4)..]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>A ten byte "clip.mp4" ("0123456789") sent with the given Range header: the head and the body.</summary>
    private static async Task<(string Head, string Body)> Send(string? range)
    {
        string dir = Path.Combine(Path.GetTempPath(), "gergur-drop-range-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "clip.mp4");
            File.WriteAllText(path, "0123456789");
            using var output = new MemoryStream();
            using (var file = File.OpenRead(path))
                await DropServer.WriteFileAsync(output, file, "clip.mp4", range, TimeSpan.FromSeconds(5), CancellationToken.None);
            string all = Encoding.UTF8.GetString(output.ToArray());
            int split = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return (all[..(split + 2)], all[(split + 4)..]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
