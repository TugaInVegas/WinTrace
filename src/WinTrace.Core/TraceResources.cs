using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace WinTrace
{
    /// <summary>
    /// Resource ids of a trace. Most are entries of the trace zip (<c>resources/…</c>, <c>snapshots/…</c>). An id like
    /// <c>playwright/web.zip!screencast/page@1-17.jpeg</c> points to an entry inside a zip that is itself a resource: step
    /// images of web steps are frames of the imported Playwright trace, read from there instead of being stored twice.
    /// </summary>
    public static class TraceResources
    {
        const string ZipSeparator = ".zip!";

        /// <summary>True for an id that points inside another resource (<c>outer.zip!entry</c>).</summary>
        public static bool IsReference(string id) => id.IndexOf(ZipSeparator, StringComparison.OrdinalIgnoreCase) > 0;

        /// <summary>The zip resource a reference points into, or null for a plain id.</summary>
        public static string? Container(string id)
        {
            var i = id.IndexOf(ZipSeparator, StringComparison.OrdinalIgnoreCase);
            return i > 0 ? id.Substring(0, i + 4) : null;
        }

        /// <summary>A reference to <paramref name="entry"/> inside the zip resource <paramref name="container"/>.</summary>
        public static string Reference(string container, string entry) => container + "!" + entry;

        /// <summary>The bytes of a resource, following a reference into its zip. Null when it is not there.</summary>
        public static byte[]? Get(Func<string, byte[]?> raw, string id)
        {
            var direct = raw(id);
            if (direct != null || !IsReference(id)) return direct;
            var container = Container(id)!;
            var outer = raw(container);
            if (outer == null) return null;
            try
            {
                using (var ms = new MemoryStream(outer, false))
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry(id.Substring(container.Length + 1));
                    if (entry == null) return null;
                    using (var s = entry.Open())
                    using (var copy = new MemoryStream())
                    {
                        s.CopyTo(copy);
                        return copy.ToArray();
                    }
                }
            }
            catch (InvalidDataException) { return null; }
        }

        /// <summary>A lookup that follows references (see <see cref="Get"/>).</summary>
        public static Func<string, byte[]?> Resolver(Func<string, byte[]?> raw) => id => Get(raw, id);

        /// <summary>A lookup over a resource dictionary that follows references (see <see cref="Get"/>).</summary>
        public static Func<string, byte[]?> Resolver(IDictionary<string, byte[]> resources) =>
            Resolver(id => resources.TryGetValue(id, out var b) ? b : null);

        /// <summary>
        /// Where the bytes of an uncompressed (stored) entry start in a zip, and how long they are; null when the entry is
        /// missing or compressed. Lets the HTML viewer show a frame straight from an embedded Playwright trace.
        /// </summary>
        public static (int Offset, int Length)? StoredEntry(byte[] zip, string name)
        {
            int U16(int i) => zip[i] | zip[i + 1] << 8;
            int U32(int i) => zip[i] | zip[i + 1] << 8 | zip[i + 2] << 16 | zip[i + 3] << 24;
            var end = -1;
            for (var i = zip.Length - 22; i >= Math.Max(0, zip.Length - 65557); i--)
                if (U32(i) == 0x06054b50) { end = i; break; }
            if (end < 0) return null;
            var p = U32(end + 16);
            var count = U16(end + 10);
            var wanted = System.Text.Encoding.UTF8.GetBytes(name);
            for (var k = 0; k < count && p >= 0 && p + 46 <= zip.Length; k++)
            {
                if (U32(p) != 0x02014b50) return null;
                int method = U16(p + 10), size = U32(p + 20), raw = U32(p + 24), nameLen = U16(p + 28), extra = U16(p + 30), comment = U16(p + 32), local = U32(p + 42);
                if (nameLen == wanted.Length && p + 46 + nameLen <= zip.Length)
                {
                    var same = true;
                    for (var j = 0; j < nameLen && same; j++) same = zip[p + 46 + j] == wanted[j];
                    if (same)
                    {
                        if (method != 0 || size != raw || size < 0 || local < 0 || local + 30 > zip.Length) return null;
                        var data = local + 30 + U16(local + 26) + U16(local + 28);
                        return data + size <= zip.Length ? (data, size) : ((int, int)?)null;
                    }
                }
                p += 46 + nameLen + extra + comment;
            }
            return null;
        }

        /// <summary>"image/jpeg", "image/png" or null, from the first bytes.</summary>
        public static string? ImageType(byte[] b) =>
            b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
            : b.Length > 3 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? "image/png"
            : null;
    }
}
