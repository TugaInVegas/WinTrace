using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace WinTrace
{
    /// <summary>One part of a trace's size (see <see cref="TraceSizes"/>).</summary>
    public sealed class SizePart
    {
        /// <summary>"Playwright trace", "Screenshots", "UI snapshots", "Video" or "Events and metadata".</summary>
        public string Name { get; set; } = "";
        public long Bytes { get; set; }
        public int Files { get; set; }
        /// <summary>For a Playwright trace: what its screencast frames take, and its size before frames were left out.</summary>
        public string? Detail { get; set; }
    }

    /// <summary>Where the bytes of a trace go, so a heavy trace is easy to spot and to explain.</summary>
    public static class TraceSizes
    {
        /// <summary>The parts of a trace zip, largest first.</summary>
        public static List<SizePart> OfZip(string zipPath)
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                TraceMetadata? meta = null;
                var entry = zip.GetEntry("trace.json");
                if (entry != null)
                    using (var r = new StreamReader(entry.Open()))
                        try { meta = System.Text.Json.JsonSerializer.Deserialize<TraceMetadata>(r.ReadToEnd(), new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
                        catch (System.Text.Json.JsonException) { }
                return Of(meta, zip.Entries.Select(e => (e.FullName, e.CompressedLength, (Func<byte[]>)(() => Read(e)))));
            }
        }

        /// <summary>The parts of a loaded trace (sizes of the files as stored, without zip compression), largest first.</summary>
        public static List<SizePart> Of(LoadedTrace t)
        {
            var items = t.Resources.Where(kv => !TraceResources.IsReference(kv.Key))
                .Select(kv => (kv.Key, (long)kv.Value.Length, (Func<byte[]>)(() => kv.Value)))
                .Concat(t.VideoFiles.Where(v => File.Exists(v.Value)).Select(v => (v.Key, new FileInfo(v.Value).Length, (Func<byte[]>)(() => Array.Empty<byte>()))));
            return Of(t.Meta, items);
        }

        static List<SizePart> Of(TraceMetadata? meta, IEnumerable<(string Name, long Bytes, Func<byte[]> Open)> entries)
        {
            var parts = new Dictionary<string, SizePart>();
            void Add(string part, long bytes, string? detail = null)
            {
                if (!parts.TryGetValue(part, out var p)) parts[part] = p = new SizePart { Name = part };
                p.Bytes += bytes;
                p.Files++;
                if (detail != null) p.Detail = p.Detail == null ? detail : p.Detail + "; " + detail;
            }
            foreach (var (name, bytes, open) in entries)
            {
                if (name.StartsWith("playwright/", StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    Add("Playwright trace", bytes, PlaywrightDetail(open(), meta?.PlaywrightTraces.FirstOrDefault(p => p.File == name)));
                else if (name.StartsWith("video/", StringComparison.Ordinal)) Add("Video", bytes);
                else if (name.StartsWith("snapshots/", StringComparison.Ordinal)) Add("UI snapshots", bytes);
                else if (name.StartsWith("resources/", StringComparison.Ordinal)) Add("Screenshots", bytes);
                else Add("Events and metadata", bytes);
            }
            return parts.Values.OrderByDescending(p => p.Bytes).ToList();
        }

        static string? PlaywrightDetail(byte[] bytes, PlaywrightTraceRef? reference)
        {
            long frames = 0;
            var count = 0;
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
                    foreach (var e in zip.Entries)
                        if (e.FullName.StartsWith("screencast/", StringComparison.Ordinal) || e.FullName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                        {
                            frames += e.CompressedLength;
                            count++;
                        }
            }
            catch (InvalidDataException) { return null; }
            var detail = count == 0 ? null : $"screencast {Mb(frames)} in {count} frames";
            if (reference?.OriginalBytes is long original)
                detail = (detail == null ? "" : detail + ", ") + $"{Mb(original)} before unused frames were left out";
            return detail;
        }

        /// <summary>
        /// One line for reports, e.g. "zip 6.6 MB, html 9.1 MB; Playwright trace 5.1 MB (screencast 3.9 MB in 160 frames),
        /// video 0.6 MB, screenshots 0.4 MB".
        /// </summary>
        public static string Line(IReadOnlyList<SizePart> parts, long? zipBytes, long? htmlBytes)
        {
            var files = new List<string>();
            if (zipBytes is long z) files.Add("zip " + Mb(z));
            if (htmlBytes is long h) files.Add("html " + Mb(h));
            var big = parts.Where(p => p.Bytes >= 50_000).Take(4)
                .Select(p => p.Name.ToLowerInvariant().Replace("playwright", "Playwright").Replace("ui ", "UI ") + " " + Mb(p.Bytes)
                             + (p.Detail != null ? $" ({p.Detail})" : ""));
            var head = string.Join(", ", files);
            var tail = string.Join(", ", big);
            return head.Length == 0 ? tail : tail.Length == 0 ? head : head + "; " + tail;
        }

        /// <summary>Bytes as "6.6 MB" or "320 KB".</summary>
        public static string Mb(long bytes) =>
            bytes >= 1_000_000 ? (bytes / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : Math.Max(1, (bytes + 500) / 1000).ToString(CultureInfo.InvariantCulture) + " KB";

        static byte[] Read(ZipArchiveEntry e)
        {
            using (var s = e.Open())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
    }
}
