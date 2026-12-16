using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace WinTrace
{
    /// <summary>A trace loaded by <see cref="TraceReader"/>.</summary>
    public sealed class LoadedTrace
    {
        public TraceMetadata Meta { get; set; } = new TraceMetadata();
        public List<TraceEvent> Events { get; set; } = new List<TraceEvent>();
        public Dictionary<string, byte[]> Resources { get; set; } = new Dictionary<string, byte[]>();
        /// <summary>zip entry name -> extracted file on disk.</summary>
        public Dictionary<string, string> VideoFiles { get; set; } = new Dictionary<string, string>();
        /// <summary>A resource by id, following references into Playwright traces (see <see cref="TraceResources"/>).</summary>
        public byte[]? Resource(string id) => TraceResources.Get(r => Resources.TryGetValue(r, out var b) ? b : null, id);
    }

    public static class TraceReader
    {
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        /// <summary>Loads everything. Videos are extracted to <paramref name="videoExtractDir"/>, or skipped when it is null.</summary>
        public static LoadedTrace Read(string zipPath, string? videoExtractDir) => Read(zipPath, videoExtractDir, true);

        /// <summary>Loads only metadata and events (no images, snapshots or videos): fast, for listing many traces.</summary>
        public static LoadedTrace ReadSummary(string zipPath) => Read(zipPath, null, false);

        /// <summary>True for an HTML report written by <see cref="TraceHtmlExporter"/> (read like a zip by every reader here).</summary>
        public static bool IsHtml(string path) =>
            path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

        static LoadedTrace Read(string zipPath, string? videoExtractDir, bool resources)
        {
            if (IsHtml(zipPath)) return ReadHtml(zipPath, videoExtractDir, resources);
            var t = new LoadedTrace();
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var e in zip.Entries.Where(e => e.Length > 0))
                {
                    if (e.FullName == "trace.json")
                        t.Meta = JsonSerializer.Deserialize<TraceMetadata>(Text(e), Json) ?? t.Meta;
                    else if (e.FullName == "events.ndjson")
                        t.Events = Text(e).Split('\n').Where(l => l.Length > 0)
                            .Select(l => JsonSerializer.Deserialize<TraceEvent>(l, Json)!).ToList();
                    else if (e.FullName.StartsWith("video/"))
                    {
                        if (videoExtractDir == null) continue;
                        Directory.CreateDirectory(videoExtractDir);
                        var dest = Path.Combine(videoExtractDir, Path.GetFileName(e.FullName));
                        using (var s = e.Open()) using (var f = File.Create(dest)) s.CopyTo(f);
                        t.VideoFiles[e.FullName] = dest;
                    }
                    else if (resources)
                        using (var s = e.Open()) using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            t.Resources[e.FullName] = ms.ToArray();
                        }
                }
            }
            if (resources) MaterializeReferences(t);
            return t;
        }

        // Step images of web steps point into the Playwright trace; copy them out once so callers can use Resources directly.
        // TraceArchive.Write leaves such copies out again when the Playwright trace is written with them.
        static void MaterializeReferences(LoadedTrace t)
        {
            foreach (var e in t.Events)
                foreach (var id in new[] { e.ScreenshotBefore, e.ScreenshotAfter })
                    if (id != null && TraceResources.IsReference(id) && !t.Resources.ContainsKey(id) && t.Resource(id) is byte[] b)
                        t.Resources[id] = b;
        }

        // The HTML report holds the same data as the zip (const D={...} in its script): metadata, events, images as data
        // URLs, UI snapshots as text, and embedded videos and Playwright traces as base64.
        static LoadedTrace ReadHtml(string path, string? videoExtractDir, bool resources)
        {
            var bytes = File.ReadAllBytes(path);
            var marker = Encoding.ASCII.GetBytes("const D=");
            var at = IndexOf(bytes, marker);
            if (at < 0) throw new InvalidDataException("not a WinTrace HTML report (no trace data found)");
            var reader = new Utf8JsonReader(new ReadOnlySpan<byte>(bytes, at + marker.Length, bytes.Length - at - marker.Length),
                new JsonReaderOptions { AllowTrailingCommas = true });
            using (var doc = JsonDocument.ParseValue(ref reader))
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("not a WinTrace HTML report (no trace data found)");
                var t = new LoadedTrace();
                if (root.TryGetProperty("meta", out var meta)) t.Meta = JsonSerializer.Deserialize<TraceMetadata>(meta.GetRawText(), Json) ?? t.Meta;
                if (root.TryGetProperty("events", out var events)) t.Events = JsonSerializer.Deserialize<List<TraceEvent>>(events.GetRawText(), Json) ?? t.Events;
                if (!root.TryGetProperty("resources", out var res) || res.ValueKind != JsonValueKind.Object) return t;
                var videos = new HashSet<string>(t.Meta.Videos.Select(v => v.Embedded).Where(v => v != null)!, StringComparer.Ordinal);
                var traces = new HashSet<string>(t.Meta.PlaywrightTraces.Select(p => p.Embedded).Where(p => p != null)!, StringComparer.Ordinal);
                foreach (var kv in res.EnumerateObject())
                {
                    var value = kv.Value.GetString() ?? "";
                    if (videos.Contains(kv.Name))
                    {
                        if (videoExtractDir == null) continue;
                        Directory.CreateDirectory(videoExtractDir);
                        var dest = Path.Combine(videoExtractDir, Path.GetFileName(kv.Name));
                        File.WriteAllBytes(dest, Convert.FromBase64String(value));
                        t.VideoFiles[kv.Name] = dest;
                    }
                    else if (!resources) continue;
                    else if (traces.Contains(kv.Name)) t.Resources[kv.Name] = Convert.FromBase64String(value);
                    else if (value.StartsWith("zipref:", StringComparison.Ordinal)) continue;   // a frame of an embedded Playwright trace: MaterializeReferences
                    else if (value.StartsWith("data:", StringComparison.Ordinal) && value.IndexOf(";base64,", StringComparison.Ordinal) is int comma && comma > 0)
                        t.Resources[kv.Name] = Convert.FromBase64String(value.Substring(comma + ";base64,".Length));
                    else t.Resources[kv.Name] = Encoding.UTF8.GetBytes(value);
                }
                // Export-time fields describe the HTML, not the trace.
                foreach (var v in t.Meta.Videos) { v.Embedded = null; v.Src = null; }
                foreach (var p in t.Meta.PlaywrightTraces) { p.Embedded = null; p.Src = null; p.InTraceZip = null; }
                if (resources) MaterializeReferences(t);
                return t;
            }
        }

        static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (var i = 0; i <= haystack.Length - needle.Length; i++)
            {
                var j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        static string Text(ZipArchiveEntry e)
        {
            using (var r = new StreamReader(e.Open(), Encoding.UTF8)) return r.ReadToEnd();
        }
    }
}
