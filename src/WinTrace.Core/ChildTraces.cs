using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinTrace
{
    /// <summary>
    /// Joins child traces (recorded by another project's code while a test ran, in the same process or a separate one)
    /// into the parent trace: their steps keep their own screenshots, UI trees and Playwright traces, are tagged with
    /// their component and sit under the parent step that ran them. <see cref="TraceSession"/> and
    /// <see cref="TraceRecorder.ImportChildTraces"/> use it; call <see cref="Merge(LoadedTrace, LoadedTrace, string)"/>
    /// to join saved traces (<c>wintrace merge --as-children</c>).
    /// </summary>
    public static class ChildTraces
    {
        /// <summary>
        /// Environment variable a parent sets for a child process (see <see cref="TraceRecorder.ChildProcessEnvironment"/>):
        /// the folder where the child's <see cref="TraceSession"/> saves its trace, whatever its outcome, for the parent to
        /// import.
        /// </summary>
        public const string DirectoryVariable = "WINTRACE_CHILD_DIR";
        /// <summary>Environment variable with the parent's <see cref="TraceMetadata.TraceId"/>.</summary>
        public const string ParentTraceVariable = "WINTRACE_PARENT_TRACE";
        /// <summary>Environment variable with the seq of the parent step that started the child process.</summary>
        public const string ParentStepVariable = "WINTRACE_PARENT_STEP";

        /// <summary>
        /// Joins <paramref name="child"/> into <paramref name="parent"/> (both loaded with <see cref="TraceReader"/>). The
        /// child's steps go under the parent step that was running when the child started (or the one the child names
        /// with <see cref="TraceMetadata.ParentStepSeq"/>), interleaved by time, and every event is renumbered.
        /// </summary>
        public static ChildTraceRef Merge(LoadedTrace parent, LoadedTrace child, string? component = null)
        {
            var anchor = Anchor(parent.Meta, parent.Events, child.Meta, child.Events);
            var reference = Join(parent.Meta, parent.Events, parent.Resources, child.Meta, child.Events, child.Resources,
                component, anchor?.Seq, anchor?.Group, parent.Events.Count == 0 ? 0 : parent.Events.Max(e => e.Seq), null);
            SortByTime(parent.Meta, parent.Events);
            return reference;
        }

        /// <summary>What a file holds: "wintrace" (a WinTrace zip or HTML report), "playwright" (a Playwright trace) or null.</summary>
        public static string? KindOf(string path)
        {
            if (TraceReader.IsHtml(path)) return "wintrace";
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                if (zip.GetEntry("events.ndjson") != null || zip.GetEntry("trace.json") != null) return "wintrace";
                if (zip.Entries.Any(e => e.FullName.EndsWith(".trace", StringComparison.OrdinalIgnoreCase))) return "playwright";
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) { }
            return null;
        }

        /// <summary>
        /// A trace made of Playwright traces recorded by another runner (e.g. one per step of a scenario): each becomes a
        /// step named after its title (or its folder, for files all called trace.zip) holding its web actions, so it can be
        /// joined as one child trace.
        /// </summary>
        public static LoadedTrace FromPlaywright(IEnumerable<string> playwrightZips, string title, ISet<string>? redact = null,
            PlaywrightScreencast screencast = PlaywrightScreencast.StepFrames)
        {
            var t = new LoadedTrace { Meta = new TraceMetadata { Title = title, Framework = "Playwright" } };
            var wrappers = new List<TraceEvent>();
            foreach (var zip in playwrightZips)
            {
                var before = new HashSet<TraceEvent>(t.Events);
                // Runners often call every file trace.zip, one folder per step: name the copy after its folder.
                var folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(zip)));
                var storedName = string.Equals(Path.GetFileName(zip), "trace.zip", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(folder)
                    ? folder + ".zip" : null;
                var r = PlaywrightTrace.Merge(t.Meta, t.Events, t.Resources, zip, redact, screencast, storedName);
                var added = t.Events.Where(e => !before.Contains(e)).ToList();
                if (added.Count == 0) continue;
                var start = added.Min(e => e.Start);
                var end = added.Max(e => e.Start.AddMilliseconds(e.DurationMs));
                var failure = added.FirstOrDefault(e => e.Kind == "error" && e.Minor != true && e.CauseSeq == null);
                var name = r.Title ?? (storedName != null ? folder : Path.GetFileNameWithoutExtension(zip));
                var wrapper = new TraceEvent
                {
                    Seq = t.Events.Max(e => e.Seq) + 1, Kind = failure != null ? "error" : "action", Name = name ?? "Playwright trace",
                    // Just before its first action, so it sorts ahead of what it holds.
                    Start = start.AddTicks(-1), DurationMs = (end - start).TotalMilliseconds, Origin = "web",
                    Error = failure?.Error, CauseSeq = failure?.Seq
                };
                foreach (var e in added) e.ParentSeq ??= wrapper.Seq;
                t.Events.Add(wrapper);
                wrappers.Add(wrapper);
            }
            SortByTime(t.Meta, t.Events);
            if (t.Events.Count > 0)
            {
                t.Meta.Started = t.Events.Min(e => e.Start);
                t.Meta.Stopped = t.Events.Max(e => e.Start.AddMilliseconds(e.DurationMs));
            }
            t.Meta.Outcome = wrappers.Any(w => w.Kind == "error") ? "failed" : "passed";
            return t;
        }

        // The parent step a child ran in: the one it names, else the innermost step running when it started.
        internal static TraceEvent? Anchor(TraceMetadata meta, IReadOnlyList<TraceEvent> events, TraceMetadata childMeta,
            IReadOnlyList<TraceEvent> childEvents)
        {
            if (childMeta.ParentStepSeq is int s && childMeta.ParentTraceId != null && childMeta.ParentTraceId == meta.TraceId
                && events.FirstOrDefault(e => e.Seq == s) is TraceEvent named)
                return named;
            if (childEvents.Count == 0) return null;
            var start = childEvents.Min(e => e.Start);
            var end = childEvents.Max(e => e.Start.AddMilliseconds(e.DurationMs));
            var steps = events.Where(e => e.Kind != "log" && e.Origin != "web").ToList();
            // The step that covers most of the child (clocks of other tools round to the millisecond, so the child may
            // seem to start just before the step that ran it); the innermost of steps that cover about as much.
            double Overlap(TraceEvent e) =>
                ((e.Start.AddMilliseconds(e.DurationMs) < end ? e.Start.AddMilliseconds(e.DurationMs) : end)
                 - (e.Start > start ? e.Start : start)).TotalMilliseconds;
            // A step's recorded end (start + duration) can fall a little before the end of its body: its duration
            // leaves out the screenshot and call-site capture at its start. So a short child at the very end of a
            // step is matched with that margin when nothing covers it.
            bool Covers(TraceEvent e, double slackMs) =>
                e.Start <= start && e.Start.AddMilliseconds(e.DurationMs + (e.CaptureMs ?? 0) + slackMs) >= start;
            return steps.Where(e => Overlap(e) > 0).OrderByDescending(e => Math.Round(Overlap(e))).ThenByDescending(e => e.Start).ThenByDescending(e => e.Seq).FirstOrDefault()
                ?? steps.Where(e => Covers(e, 0)).OrderByDescending(e => e.Start).ThenByDescending(e => e.Seq).FirstOrDefault()
                ?? steps.Where(e => Covers(e, 50)).OrderByDescending(e => e.Start).ThenByDescending(e => e.Seq).FirstOrDefault();
        }

        /// <summary>
        /// Adds the child's events after <paramref name="seqBase"/> (the child's seqs shifted by it), its resources and
        /// Playwright traces, and a <see cref="ChildTraceRef"/>. The child's events are moved, not copied.
        /// </summary>
        internal static ChildTraceRef Join(TraceMetadata meta, List<TraceEvent> events, IDictionary<string, byte[]> resources,
            TraceMetadata childMeta, IEnumerable<TraceEvent> childEvents, IReadOnlyDictionary<string, byte[]> childResources,
            string? component, int? anchorSeq, string? parentGroup, int seqBase, string? file)
        {
            var name = Clean(component) ?? Clean(childMeta.Component) ?? Clean(childMeta.Title) ?? "child";
            var moved = childEvents.OrderBy(e => e.Seq).ToList();

            // Playwright traces of the child keep their files; rename one whose name is taken.
            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in childMeta.PlaywrightTraces)
            {
                var target = p.File;
                for (var i = 2; meta.PlaywrightTraces.Any(x => x.File == target) || renamed.ContainsValue(target)
                                || (resources.ContainsKey(target) && !SameBytes(resources[target], childResources, p.File)); i++)
                    target = Path.GetDirectoryName(p.File)!.Replace('\\', '/') + "/" + Path.GetFileNameWithoutExtension(p.File) + "-" + i + Path.GetExtension(p.File);
                renamed[p.File] = target;
            }
            string? Rename(string? id)
            {
                if (id == null) return null;
                foreach (var kv in renamed)
                    if (kv.Key != kv.Value && (id == kv.Key || id.StartsWith(kv.Key + "!", StringComparison.Ordinal)))
                        return kv.Value + id.Substring(kv.Key.Length);
                return id;
            }
            foreach (var kv in childResources)
            {
                // Copies of frames inside a Playwright trace (made when the child was read) are not stored twice.
                if (kv.Key.IndexOf('!') >= 0) continue;
                var key = Rename(kv.Key)!;
                if (!resources.ContainsKey(key)) resources[key] = kv.Value;
            }
            foreach (var p in childMeta.PlaywrightTraces)
                meta.PlaywrightTraces.Add(new PlaywrightTraceRef
                {
                    File = renamed[p.File], Title = p.Title, PlaywrightVersion = p.PlaywrightVersion, Actions = p.Actions, Frames = p.Frames,
                    OriginalBytes = p.OriginalBytes
                });

            var map = moved.ToDictionary(e => e.Seq, e => seqBase + e.Seq);
            foreach (var e in moved)
            {
                e.Seq = map[e.Seq];
                if (e.CauseSeq is int c) e.CauseSeq = map.TryGetValue(c, out var nc) ? nc : (int?)null;
                e.ParentSeq = e.ParentSeq is int p && map.TryGetValue(p, out var np) ? np : anchorSeq;
                e.Component ??= name;
                e.Group = parentGroup == null ? e.Group : e.Group == null ? parentGroup : parentGroup + " / " + e.Group;
                e.ScreenshotBefore = Rename(e.ScreenshotBefore);
                e.ScreenshotAfter = Rename(e.ScreenshotAfter);
                e.Snapshot = Rename(e.Snapshot);
                if (e.Diagnostics != null && e.Diagnostics.TryGetValue(PlaywrightTrace.TraceFileKey, out var pw))
                    e.Diagnostics[PlaywrightTrace.TraceFileKey] = Rename(pw)!;
            }
            events.AddRange(moved);
            if (moved.Count > 0 && (meta.Started == default || moved.Min(e => e.Start) < meta.Started)) meta.Started = moved.Min(e => e.Start);

            // Children of the child (grandchildren) keep their own entry.
            foreach (var g in childMeta.Children)
            {
                g.FirstSeq = map.TryGetValue(g.FirstSeq, out var f) ? f : g.FirstSeq + seqBase;
                g.LastSeq = map.TryGetValue(g.LastSeq, out var l) ? l : g.LastSeq + seqBase;
                g.ParentSeq = g.ParentSeq is int gp && map.TryGetValue(gp, out var ngp) ? ngp : anchorSeq;
                meta.Children.Add(g);
            }
            var reference = new ChildTraceRef
            {
                Component = name,
                Title = childMeta.Title,
                Outcome = childMeta.Outcome,
                FailureMessage = childMeta.FailureMessage,
                TraceId = childMeta.TraceId,
                ParentSeq = anchorSeq,
                FirstSeq = moved.Count == 0 ? seqBase : moved[0].Seq,
                LastSeq = moved.Count == 0 ? seqBase : moved[moved.Count - 1].Seq,
                Steps = moved.Count(e => e.Kind != "log" && e.Component == name),
                Errors = moved.Count(e => e.Kind == "error" && e.CauseSeq == null && e.Component == name),
                Started = moved.Count == 0 ? childMeta.Started : moved.Min(e => e.Start),
                Stopped = childMeta.Stopped ?? (moved.Count == 0 ? (DateTimeOffset?)null : moved.Max(e => e.Start.AddMilliseconds(e.DurationMs))),
                File = file,
                Context = new Dictionary<string, string>(childMeta.Context)
            };
            meta.Children.Add(reference);
            return reference;
        }

        /// <summary>Renumbers the events in time order (ties keep their order) and follows every seq reference.</summary>
        internal static void SortByTime(TraceMetadata meta, List<TraceEvent> events)
        {
            // A step never sorts before the step it is in, even when its clock says it started a moment earlier.
            var bySeq = new Dictionary<int, TraceEvent>();
            foreach (var e in events) if (!bySeq.ContainsKey(e.Seq)) bySeq[e.Seq] = e;
            var keys = new Dictionary<TraceEvent, (DateTimeOffset At, int Depth)>();
            (DateTimeOffset At, int Depth) Key(TraceEvent e, int guard)
            {
                if (keys.TryGetValue(e, out var k)) return k;
                k = (e.Start, 0);
                if (guard < 64 && e.ParentSeq is int p && p != e.Seq && bySeq.TryGetValue(p, out var parent))
                {
                    var pk = Key(parent, guard + 1);
                    k = (pk.At > e.Start ? pk.At : e.Start, pk.Depth + 1);
                }
                keys[e] = k;
                return k;
            }
            var ordered = events.Select((e, i) => (e, i, k: Key(e, 0))).OrderBy(x => x.k.At).ThenBy(x => x.k.Depth).ThenBy(x => x.e.Seq).ThenBy(x => x.i)
                .Select(x => x.e).ToList();
            var map = new Dictionary<int, int>();
            for (var i = 0; i < ordered.Count; i++) if (!map.ContainsKey(ordered[i].Seq)) map[ordered[i].Seq] = i + 1;
            for (var i = 0; i < ordered.Count; i++) ordered[i].Seq = i + 1;
            Remap(meta, ordered, map, alreadyRenumbered: true);
            events.Clear();
            events.AddRange(ordered);
        }

        /// <summary>
        /// Follows a renumbering (old seq to new) in cause and parent references and in <see cref="TraceMetadata.Children"/>.
        /// </summary>
        internal static void Remap(TraceMetadata meta, IEnumerable<TraceEvent> events, IDictionary<int, int> map, bool alreadyRenumbered)
        {
            foreach (var e in events)
            {
                if (e.CauseSeq is int c && map.TryGetValue(c, out var nc)) e.CauseSeq = nc;
                if (e.ParentSeq is int p && map.TryGetValue(p, out var np)) e.ParentSeq = np;
            }
            foreach (var ch in meta.Children)
            {
                if (ch.ParentSeq is int p && map.TryGetValue(p, out var np)) ch.ParentSeq = np;
                if (map.TryGetValue(ch.FirstSeq, out var f)) ch.FirstSeq = f;
                if (map.TryGetValue(ch.LastSeq, out var l)) ch.LastSeq = l;
            }
            // In time order a child's events may no longer be one run of seqs: keep its first and last.
            var list = events as IList<TraceEvent> ?? events.ToList();
            foreach (var ch in meta.Children)
            {
                var own = list.Where(e => e.Component == ch.Component && e.Start >= ch.Started.AddMilliseconds(-1)
                                          && (ch.Stopped == null || e.Start <= ch.Stopped.Value.AddMilliseconds(1))).Select(e => e.Seq).ToList();
                if (own.Count == 0) continue;
                ch.FirstSeq = own.Min();
                ch.LastSeq = own.Max();
            }
        }

        static bool SameBytes(byte[] a, IReadOnlyDictionary<string, byte[]> childResources, string key) =>
            childResources.TryGetValue(key, out var b) && a.Length == b.Length && a.SequenceEqual(b);

        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) || s == "WinTrace" ? null : s!.Trim();
    }
}
