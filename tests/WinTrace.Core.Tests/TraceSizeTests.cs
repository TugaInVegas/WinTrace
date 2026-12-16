using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using WinTrace;
using Xunit;

public class TraceSizeTests
{
    static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wintrace-size", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    // A Playwright trace with a screencast frame every 100 ms for 10 s and an action every second, like a real
    // recording: most frames are never shown by any step.
    static string ScreencastTrace(string dir, int frames = 100, int actions = 10, int frameBytes = 2_000)
    {
        var path = Path.Combine(dir, "web.zip");
        var rnd = new Random(7);
        var sb = new StringBuilder();
        sb.Append($"{{\"type\":\"context-options\",\"version\":8,\"wallTime\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"monotonicTime\":0}}\n");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (var f = 0; f < frames; f++)
            {
                var name = $"screencast/page@p-{1000 + f}.jpeg";
                sb.Append($"{{\"type\":\"screencast-frame\",\"pageId\":\"page@p\",\"file\":\"{name}\",\"width\":800,\"height\":600,\"timestamp\":{f * 100}}}\n");
                var b = new byte[frameBytes]; rnd.NextBytes(b); b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF;
                using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                s.Write(b, 0, b.Length);
            }
            for (var c = 0; c < actions; c++)
            {
                var at = c * 1000 + 30;
                sb.Append($"{{\"type\":\"before\",\"callId\":\"call@{c}\",\"startTime\":{at},\"class\":\"Frame\",\"method\":\"click\",\"params\":{{\"selector\":\"#b{c}\"}}}}\n");
                sb.Append($"{{\"type\":\"after\",\"callId\":\"call@{c}\",\"endTime\":{at + 200}}}\n");
            }
            using var w = new StreamWriter(zip.CreateEntry("trace.trace").Open());
            w.Write(sb.ToString());
        }
        return path;
    }

    static TraceRecorder Imported(string pw, PlaywrightScreencast mode = PlaywrightScreencast.StepFrames)
    {
        var rec = new TraceRecorder(null, new TraceOptions { PlaywrightScreencast = mode });
        rec.ImportPlaywrightTrace(pw);
        return rec;
    }

    static int FrameLines(byte[] pwZip)
    {
        using var z = new ZipArchive(new MemoryStream(pwZip));
        using var r = new StreamReader(z.GetEntry("trace.trace")!.Open());
        return Regex.Matches(r.ReadToEnd(), "\"screencast-frame\"").Count;
    }

    [Fact]
    public void Step_frames_only_keeps_the_frames_steps_show_and_the_trace_still_lists_them()
    {
        var dir = TempDir();
        var pw = ScreencastTrace(dir);
        var rec = Imported(pw);
        var zip = rec.Save(Path.Combine(dir, "t.zip"));
        var t = TraceReader.Read(zip, null);

        var p = Assert.Single(t.Meta.PlaywrightTraces);
        Assert.Equal(new FileInfo(pw).Length, p.OriginalBytes);
        Assert.InRange(p.Frames, 10, 30);   // the frames steps show, one every 2 s, and the last
        var slim = t.Resources[p.File];
        Assert.True(slim.Length < new FileInfo(pw).Length / 3);
        Assert.Equal(p.Frames, FrameLines(slim));
        using (var z = new ZipArchive(new MemoryStream(slim)))
            Assert.Equal(p.Frames, z.Entries.Count(e => e.FullName.StartsWith("screencast/")));

        // Every step still has its picture, read from the frame inside the Playwright trace.
        var steps = t.Events.Where(e => e.Kind != "log").ToList();
        Assert.Equal(10, steps.Count);
        Assert.All(steps, e =>
        {
            Assert.NotNull(e.ScreenshotAfter);
            Assert.True(t.Resources.ContainsKey(e.ScreenshotAfter!));
            Assert.Equal(0xFF, t.Resources[e.ScreenshotAfter!][0]);
        });
    }

    [Fact]
    public void All_keeps_every_frame()
    {
        var dir = TempDir();
        var pw = ScreencastTrace(dir);
        var t = TraceReader.Read(Imported(pw, PlaywrightScreencast.All).Save(Path.Combine(dir, "t.zip")), null);
        var p = Assert.Single(t.Meta.PlaywrightTraces);
        Assert.Null(p.OriginalBytes);
        Assert.Equal(100, FrameLines(t.Resources[p.File]));
    }

    [Fact]
    public void Step_pictures_are_references_not_copies()
    {
        var dir = TempDir();
        var zip = Imported(ScreencastTrace(dir)).Save(Path.Combine(dir, "t.zip"));
        using var z = ZipFile.OpenRead(zip);
        Assert.Single(z.Entries, e => e.FullName.EndsWith(".zip"));
        Assert.DoesNotContain(z.Entries, e => e.FullName.EndsWith(".jpeg") || e.FullName.EndsWith(".jpg"));
        using var r = new StreamReader(z.GetEntry("events.ndjson")!.Open());
        Assert.Contains("web.zip!screencast/", r.ReadToEnd());
    }

    [Fact]
    public void Embedded_html_points_into_the_trace_and_reads_back()
    {
        var dir = TempDir();
        var rec = Imported(ScreencastTrace(dir));
        var html = rec.SaveHtml(Path.Combine(dir, "t.html"));
        var text = File.ReadAllText(html);
        Assert.Contains("zipref:", text);
        Assert.DoesNotContain("\\u002B", text);   // base64 is not escaped
        Assert.DoesNotContain("data:image/jpeg", text);

        var t = TraceReader.Read(html, null);
        var steps = t.Events.Where(e => e.Kind != "log").ToList();
        Assert.Equal(10, steps.Count);
        Assert.All(steps, e => Assert.True(t.Resources.ContainsKey(e.ScreenshotAfter!)));
        var p = Assert.Single(t.Meta.PlaywrightTraces);
        Assert.True(t.Resources.ContainsKey(p.File));
        Assert.Null(p.Embedded);
    }

    [Fact]
    public void Html_can_leave_the_playwright_trace_in_the_trace_zip()
    {
        var dir = TempDir();
        var rec = Imported(ScreencastTrace(dir));
        rec.Save(Path.Combine(dir, "t.zip"));
        var embedded = rec.SaveHtml(Path.Combine(dir, "a.html"));
        var html = rec.ExportHtml(Path.Combine(dir, "b.html"), true, HtmlPlaywrightTrace.FromTraceZip, "t.zip")[0];
        Assert.Contains("\"inTraceZip\":\"t.zip\"", File.ReadAllText(html));
        Assert.True(new FileInfo(html).Length < new FileInfo(embedded).Length);

        // Step pictures are still in the HTML itself.
        var t = TraceReader.Read(html, null);
        Assert.All(t.Events.Where(e => e.Kind != "log"), e => Assert.True(t.Resources.ContainsKey(e.ScreenshotAfter!)));
    }

    [Fact]
    public void Sizes_name_the_playwright_trace_and_what_was_left_out()
    {
        var dir = TempDir();
        var pw = ScreencastTrace(dir, frameBytes: 20_000);
        var zip = Imported(pw).Save(Path.Combine(dir, "t.zip"));
        var parts = TraceSizes.OfZip(zip);
        var p = parts.Single(x => x.Name == "Playwright trace");
        Assert.Contains("frames", p.Detail);
        Assert.Contains("before unused frames were left out", p.Detail);
        Assert.Equal(parts.OrderByDescending(x => x.Bytes).First().Name, parts[0].Name);

        var line = TraceSizes.Line(parts, new FileInfo(zip).Length, 2_500_000);
        Assert.StartsWith("zip ", line);
        Assert.Contains("html 2.5 MB", line);
        Assert.Contains("Playwright trace", line);

        var loaded = TraceSizes.Of(TraceReader.Read(zip, null));
        Assert.Equal(p.Bytes > 0, loaded.Single(x => x.Name == "Playwright trace").Bytes > 0);
    }

    [Fact]
    public void Report_ends_with_the_trace_size()
    {
        var dir = TempDir();
        var pw = ScreencastTrace(dir);
        var rec = Imported(pw);
        var md = TraceReport.Markdown(rec.GetMetadata(), rec.Events.ToList(), id => null, "x.zip", "x.html", null, "zip 1.0 MB; Playwright trace 1.0 MB");
        Assert.Contains("Trace size: zip 1.0 MB", md);
    }

    [Fact]
    public void Resource_reference_reads_the_entry_inside_a_nested_zip()
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        using (var s = z.CreateEntry("a/b.png", CompressionLevel.NoCompression).Open())
            s.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2 }, 0, 6);
        var outer = ms.ToArray();
        var id = TraceResources.Reference("playwright/w.zip", "a/b.png");
        Assert.True(TraceResources.IsReference(id));
        Assert.Equal("playwright/w.zip", TraceResources.Container(id));
        var bytes = TraceResources.Get(r => r == "playwright/w.zip" ? outer : null, id);
        Assert.Equal(6, bytes!.Length);
        Assert.Equal("image/png", TraceResources.ImageType(bytes));
        var at = TraceResources.StoredEntry(outer, "a/b.png");
        Assert.NotNull(at);
        Assert.Equal(0x89, outer[at!.Value.Offset]);
        Assert.Null(TraceResources.Get(r => null, id));
    }
}
