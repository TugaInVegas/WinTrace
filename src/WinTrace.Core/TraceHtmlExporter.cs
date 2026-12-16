using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace WinTrace
{
    public static class TraceHtmlExporter
    {
        /// <summary>Writes the HTML report and returns its path. See <see cref="Export(string, TraceMetadata, IEnumerable{TraceEvent}, Func{string, byte[]}, IDictionary{string, string}, bool, bool)"/>.</summary>
        public static string Write(string path, TraceMetadata meta, IEnumerable<TraceEvent> events, Func<string, byte[]?> resource,
            IDictionary<string, string>? videoFiles = null, bool embedVideo = true) =>
            Export(path, meta, events, resource, videoFiles, embedVideo, true)[0];

        /// <summary>
        /// Writes the HTML report. With <paramref name="embedVideo"/> (default) videos go inside the HTML, so the one file
        /// is enough (e.g. as a CI attachment). Otherwise they are copied to <c>&lt;name&gt;_files/</c> next to it.
        /// Returns every file written, the HTML first.
        /// </summary>
        public static IReadOnlyList<string> Export(string path, TraceMetadata meta, IEnumerable<TraceEvent> events, Func<string, byte[]?> resource,
            IDictionary<string, string>? videoFiles = null, bool embedVideo = true) =>
            Export(path, meta, events, resource, videoFiles, embedVideo, true);

        /// <summary>
        /// As <see cref="Export(string, TraceMetadata, IEnumerable{TraceEvent}, Func{string, byte[]}, IDictionary{string, string}, bool)"/>;
        /// Playwright traces merged into the trace are embedded too (default) or copied next to the HTML, so the viewer can
        /// hand them to Playwright's trace viewer.
        /// </summary>
        public static IReadOnlyList<string> Export(string path, TraceMetadata meta, IEnumerable<TraceEvent> events, Func<string, byte[]?> resource,
            IDictionary<string, string>? videoFiles, bool embedVideo, bool embedPlaywrightTraces) =>
            Export(path, meta, events, resource, videoFiles, embedVideo,
                embedPlaywrightTraces ? HtmlPlaywrightTrace.Embed : HtmlPlaywrightTrace.Files, null);

        /// <summary>
        /// As <see cref="Export(string, TraceMetadata, IEnumerable{TraceEvent}, Func{string, byte[]}, IDictionary{string, string}, bool)"/>,
        /// choosing how Playwright traces are carried. <paramref name="traceZipName"/> is the trace zip next to the HTML,
        /// used by <see cref="HtmlPlaywrightTrace.FromTraceZip"/> (without it that mode falls back to <c>Files</c>).
        /// </summary>
        public static IReadOnlyList<string> Export(string path, TraceMetadata meta, IEnumerable<TraceEvent> events, Func<string, byte[]?> resource,
            IDictionary<string, string>? videoFiles, bool embedVideo, HtmlPlaywrightTrace playwright, string? traceZipName)
        {
            resource = TraceResources.Resolver(resource);
            var opts = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                // Fewer escapes in the (mostly base64) payload; "</" and "<!--" are escaped below for the <script> block.
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            var evs = events.OrderBy(e => e.Seq).ToList();
            var written = new List<string> { path };
            var res = new Dictionary<string, string>();
            foreach (var e in evs)
                foreach (var id in new[] { e.ScreenshotBefore, e.ScreenshotAfter, e.Snapshot })
                {
                    if (id == null || res.ContainsKey(id)) continue;
                    var bytes = resource(id);
                    if (bytes == null) continue;
                    res[id] = TraceResources.ImageType(bytes) is string type ? "data:" + type + ";base64," + Convert.ToBase64String(bytes)
                        : Encoding.UTF8.GetString(bytes);
                }

            var stem = Path.GetFileNameWithoutExtension(path);
            var filesDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", stem + "_files");
            foreach (var v in meta.Videos)
            {
                if (videoFiles == null || !videoFiles.TryGetValue(v.File, out var src) || !File.Exists(src)) continue;
                if (embedVideo)
                {
                    // Raw base64; the viewer turns it into a Blob URL, which is also seekable everywhere.
                    res[v.File] = Convert.ToBase64String(File.ReadAllBytes(src));
                    v.Embedded = v.File;
                    v.Src = null;
                    continue;
                }
                Directory.CreateDirectory(filesDir);
                var dest = Path.Combine(filesDir, Path.GetFileName(v.File));
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    File.Copy(src, dest, true);
                v.Src = Uri.EscapeUriString(stem + "_files/" + Path.GetFileName(v.File));
                written.Add(dest);
            }
            foreach (var p in meta.PlaywrightTraces)
            {
                var bytes = resource(p.File);
                if (bytes == null) continue;
                if (playwright == HtmlPlaywrightTrace.FromTraceZip && traceZipName != null)
                {
                    p.InTraceZip = traceZipName;
                    p.Embedded = null;
                    p.Src = null;
                    continue;
                }
                if (playwright == HtmlPlaywrightTrace.Embed)
                {
                    res[p.File] = Convert.ToBase64String(bytes);
                    p.Embedded = p.File;
                    p.Src = null;
                    continue;
                }
                Directory.CreateDirectory(filesDir);
                var dest = Path.Combine(filesDir, Path.GetFileName(p.File));
                File.WriteAllBytes(dest, bytes);
                p.Src = Uri.EscapeUriString(stem + "_files/" + Path.GetFileName(p.File));
                written.Add(dest);
            }
            // Step images that are frames of a Playwright trace embedded above: the viewer reads them from it
            // ("zipref:offset:length:type:container") instead of a second base64 copy.
            var embeddedTraces = meta.PlaywrightTraces.Where(p => p.Embedded != null).ToDictionary(p => p.File, p => resource(p.File));
            foreach (var id in res.Keys.ToList())
            {
                if (TraceResources.Container(id) is not string container || !embeddedTraces.TryGetValue(container, out var zipBytes) || zipBytes == null) continue;
                var frame = res[id];
                var type = frame.StartsWith("data:", StringComparison.Ordinal) ? frame.Substring(5, frame.IndexOf(';') - 5) : null;
                if (type != null && TraceResources.StoredEntry(zipBytes, id.Substring(container.Length + 1)) is (int at, int length))
                    res[id] = $"zipref:{at}:{length}:{type}:{container}";
            }
            var warnings = TraceAnalysis.EnvironmentWarnings(meta);
            var framework = TraceAnalysis.FrameworkLabel(meta, evs);
            var diagnosis = TraceAnalysis.IsFailed(meta, evs) || meta.Outcome == "aborted" ? TraceAnalysis.Diagnose(meta, evs, resource) : null;
            var data = JsonSerializer.Serialize(new
            {
                meta, events = evs, resources = res, warnings, framework,
                diagnosis = diagnosis == null ? null : new { diagnosis.Cause, diagnosis.Confidence, diagnosis.Summary, diagnosis.Fix, diagnosis.StepSeq }
            }, opts)
                .Replace("</", "<\\/").Replace("<!--", "\\u003C!--");

            string template;
            using (var s = typeof(TraceHtmlExporter).GetTypeInfo().Assembly.GetManifestResourceStream("viewer.html")!)
            using (var r = new StreamReader(s, Encoding.UTF8)) template = r.ReadToEnd();

            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, template.Replace("/*__TRACE_DATA__*/null", data), new UTF8Encoding(false));
            return written;
        }
    }
}
