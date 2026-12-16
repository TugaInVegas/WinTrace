using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WinTrace
{
    /// <summary>
    /// A Markdown summary of a trace: outcome, the failing step with its error and stack trace, UI elements that
    /// resemble a locator that failed, every step, and the UI tree. Meant for people reading CI output and for AI
    /// agents, which read text and images more easily than an interactive HTML page.
    /// </summary>
    public static class TraceReport
    {
        public static string Markdown(TraceMetadata meta, IReadOnlyList<TraceEvent> events, Func<string, byte[]?> resource,
            string? traceFile = null, string? htmlFile = null, string? failureImageFile = null) =>
            Markdown(meta, events, resource, traceFile, htmlFile, failureImageFile, null);

        /// <summary>
        /// As <see cref="Markdown(TraceMetadata, IReadOnlyList{TraceEvent}, Func{string, byte[]}, string, string, string)"/>,
        /// ending with <paramref name="sizeLine"/> (see <see cref="TraceSizes.Line"/>) when given.
        /// </summary>
        public static string Markdown(TraceMetadata meta, IReadOnlyList<TraceEvent> events, Func<string, byte[]?> resource,
            string? traceFile, string? htmlFile, string? failureImageFile, string? sizeLine)
        {
            resource = TraceResources.Resolver(resource);
            var inv = CultureInfo.InvariantCulture;
            string Secs(double ms) => (ms / 1000).ToString("0.00", inv) + " s";
            string Off(TraceEvent e) => "+" + (e.Start - meta.Started).TotalSeconds.ToString("0.00", inv) + " s";
            string? Text(string? id) { var b = id == null ? null : resource(id); return b == null ? null : Encoding.UTF8.GetString(b); }
            string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

            var failed = TraceAnalysis.IsFailed(meta, events);
            var errors = TraceAnalysis.StepErrors(events);
            var step = TraceAnalysis.FailureStep(meta, events, out var outside);
            var total = events.Count == 0 ? 0 : events.Max(e => (e.Start - meta.Started).TotalMilliseconds + e.DurationMs);
            var sb = new StringBuilder();

            var aborted = meta.Outcome == "aborted";
            sb.Append("# ").Append(meta.Title).Append(aborted ? " — ABORTED" : failed ? " — FAILED" : " — passed").AppendLine().AppendLine();
            sb.Append("- Outcome: **").Append(aborted ? "aborted (did not finish)" : failed ? "failed" : "passed").Append("**")
              .Append(meta.Outcome == null ? " (from step errors; the test framework did not report it)" : "")
              .Append(!failed && errors.Count > 0 ? $" with {errors.Count} recovered step error(s)" : "").AppendLine();
            if (failed && meta.FailureMessage != null) sb.Append("- Failure message: `").Append(meta.FailureMessage.Replace("`", "'")).AppendLine("`");
            sb.Append("- Started: ").Append(meta.Started.ToString("u", inv)).Append(", duration ").Append(Secs(total))
              .Append(", ").Append(events.Count(e => e.Kind != "log")).Append(" steps")
              .Append(TraceAnalysis.FrameworkLabel(meta, events) is string fw && fw.Length > 0 ? ", " + fw : "").AppendLine();
            foreach (var ch in meta.Children ?? new List<ChildTraceRef>())
                sb.Append("- Child trace: **").Append(ch.Component).Append("** \"").Append(ch.Title).Append("\", ")
                  .Append(ch.Outcome ?? "no outcome").Append(", ").Append(ch.Steps).Append(" steps (#").Append(ch.FirstSeq).Append("–#").Append(ch.LastSeq).Append(')')
                  .Append(ch.ParentSeq is int ps ? $", run by step #{ps}" : "").AppendLine();
            foreach (var kv in meta.Context ?? new Dictionary<string, string>()) sb.Append("- ").Append(kv.Key).Append(": `").Append(kv.Value.Replace("`", "'")).AppendLine("`");
            if (traceFile != null) sb.Append("- Trace: `").Append(traceFile).AppendLine("`");
            if (htmlFile != null) sb.Append("- Viewer: `").Append(htmlFile).AppendLine("` (open in a browser)");
            if (failureImageFile != null) sb.Append("- Screenshot at the failure: `").Append(failureImageFile).AppendLine("`");
            sb.AppendLine();
            foreach (var w in TraceAnalysis.EnvironmentWarnings(meta)) sb.Append("> **Environment:** ").AppendLine(w).AppendLine();
            if (aborted)
                sb.AppendLine("> Recovered from the live trace of a test that did not finish. Web steps (merged Playwright traces) and the " +
                    "video are added when a test finishes, so this trace has neither; screenshots, steps and context are complete up to where it stopped.").AppendLine();

            Diagnosis? diagnosis = null;
            if (failed || aborted)
            {
                diagnosis = TraceAnalysis.Diagnose(meta, events, resource);
                sb.AppendLine("## Diagnosis").AppendLine();
                sb.Append("**Cause:** `").Append(diagnosis.Cause).Append("` (").Append(diagnosis.Confidence).Append(" confidence). ").AppendLine(diagnosis.Summary).AppendLine();
                if (diagnosis.Fix.Length > 0) sb.Append("**Fix:** ").AppendLine(diagnosis.Fix).AppendLine();
                foreach (var ev in diagnosis.Evidence) sb.Append("- Seen: ").AppendLine(ev);
                if (diagnosis.Evidence.Count > 0) sb.AppendLine();
                if (diagnosis.Ui.Length > 0)
                {
                    sb.Append("UI at the failure, the part that matters (").Append(diagnosis.UiElements).Append(" elements in all")
                      .Append(traceFile != null ? $"; every element: `wintrace inspect \"{traceFile}\" --tree`" : "").AppendLine("):").AppendLine()
                      .AppendLine("```").Append(diagnosis.Ui.TrimEnd()).AppendLine().AppendLine("```").AppendLine();
                }
            }

            if (step != null && (failed || errors.Count > 0))
            {
                var captured = TraceAnalysis.CaptureFor(step, events);
                var detailFrom = step.CauseSeq is int c ? events.FirstOrDefault(e => e.Seq == c) ?? step : step;
                sb.AppendLine(failed ? "## Failure" : "## First recovered error").AppendLine();
                if (outside)
                    sb.Append(TraceAnalysis.OutsideStepsText(meta, events)).AppendLine(". The last recorded step was:").AppendLine();
                sb.Append("Step #").Append(step.Seq).Append(" **").Append(step.Name).Append("**");
                if (step.Target != null) sb.Append(" `").Append(step.Target).Append('`');
                if (step.Group != null) sb.Append(" (group: ").Append(step.Group).Append(')');
                if (step.Origin == "web") sb.Append(" [web, Playwright]");
                if (step.Component != null) sb.Append(" in the child trace of **").Append(step.Component).Append("**");
                if (step.Location != null) sb.Append(", called from `").Append(step.Location).Append('`');
                sb.Append(", ").Append(Off(step)).AppendLine().AppendLine();
                // The failure message usually repeats the step's error: show it once.
                if (step.Error != null && !(meta.FailureMessage != null && meta.FailureMessage.IndexOf(StripType(step.Error), StringComparison.Ordinal) >= 0))
                    sb.Append("Error: `").Append(step.Error.Replace("`", "'")).AppendLine("`").AppendLine();

                var snapshot = Text(captured.Snapshot);
                var locator = step.Kind == "error" ? TraceAnalysis.GuessLocator(detailFrom, events) : null;
                var similar = locator != null ? TraceAnalysis.FindSimilar(snapshot, locator) : Array.Empty<SimilarElement>();
                // A close match makes the weak ones noise.
                if (similar.Any(s => s.Score >= 0.7)) similar = similar.Where(s => s.Score >= 0.7).ToList();
                if (similar.Count > 0)
                {
                    sb.Append("UI elements similar to `").Append(TraceAnalysis.LocatorValue(locator)).AppendLine("` (possible typo or renamed element):").AppendLine();
                    sb.AppendLine("| Match | Element | Suggested locator |").AppendLine("|---|---|---|");
                    foreach (var s in similar)
                        sb.Append("| ").Append((s.Score * 100).ToString("0", inv)).Append("% | ").Append(Cell(s.Element.Describe()))
                          .Append(" | `").Append(s.Locator?.Locator ?? s.Element.SuggestedLocator()).Append('`')
                          .Append(s.Locator != null && !s.Locator.Unique ? $" (matches {s.Locator.Matches} elements)" : "").AppendLine(" |");
                    sb.AppendLine();
                }
                else if (step.Kind == "error" && snapshot != null)
                    sb.AppendLine(locator == null
                        ? "No locator was recorded for this step, so no similar elements can be suggested."
                        : $"No UI element resembles `{TraceAnalysis.LocatorValue(locator)}`: it may not exist yet (add a wait), be in another window, or the action that shows it did not happen (a menu or dropdown that did not open)."
                          + (failureImageFile != null ? $" The screenshot at the failure (`{failureImageFile}`) shows what was on screen." : "")).AppendLine();

                if (captured != step && captured != detailFrom)
                    sb.Append("Screenshot and UI tree were captured by the enclosing step #").Append(captured.Seq).Append(" (").Append(captured.Name).AppendLine(").").AppendLine();
                if (detailFrom.ErrorDetail != null)
                    sb.AppendLine("<details><summary>Stack trace</summary>").AppendLine().AppendLine("```")
                      .AppendLine(UserFrames(detailFrom.ErrorDetail.TrimEnd())).AppendLine("```").AppendLine().AppendLine("</details>").AppendLine();

                var others = TraceAnalysis.ParseTree(snapshot).Where(e => e.Tag == "ProcessWindow").ToList();
                if (others.Count > 0)
                {
                    sb.AppendLine("Other windows of the app that were open (popups, dropdowns, dialogs):").AppendLine();
                    foreach (var w in others)
                        sb.Append("- ").Append(string.IsNullOrEmpty(w.Name) ? "(no title)" : "\"" + w.Name + "\"").Append(" class `").Append(w.ClassName)
                          .Append("` at ").Append(w.X).Append(',').Append(w.Y).Append(", ").Append(w.Width).Append('x').Append(w.Height).AppendLine();
                    sb.AppendLine();
                }
                var diag = step.Diagnostics ?? captured.Diagnostics;
                var previous = events.Where(e => e.Seq < step.Seq && e.Kind != "log").OrderByDescending(e => e.Seq).FirstOrDefault();
                var notes = new List<string>();
                if (diag != null && diag.TryGetValue("appResponding", out var resp) && resp == "no") notes.Add("the app window was **not responding** at the end of this step");
                if (diag != null && diag.TryGetValue("appCpu", out var cpu)) notes.Add("app CPU during the step: " + cpu);
                if (previous?.Diagnostics != null && previous.Diagnostics.TryGetValue("screen", out var scr) && scr == "unchanged")
                    notes.Add($"the screen did **not change** after the previous step (#{previous.Seq} {previous.Name} {previous.Target}): its action may not have taken effect");
                if (previous?.Diagnostics != null && previous.Diagnostics.TryGetValue("appResponding", out var presp) && presp == "no")
                    notes.Add($"the app was not responding after the previous step (#{previous.Seq})");
                if (notes.Count > 0) sb.Append("Observed: ").Append(string.Join("; ", notes)).AppendLine(".").AppendLine();

                // A failed test shows the part of the tree that matters under Diagnosis; the whole tree costs an agent
                // thousands of tokens and is one command away.
                if (snapshot != null && (diagnosis == null || diagnosis.Ui.Length == 0))
                {
                    var tree = TraceAnalysis.CompactTree(snapshot, 250);
                    sb.AppendLine("<details><summary>UI tree at the failure</summary>").AppendLine().AppendLine("```")
                      .AppendLine(tree.TrimEnd()).AppendLine("```").AppendLine().AppendLine("</details>").AppendLine();
                }
            }

            sb.AppendLine("## Steps").AppendLine();
            var misses = events.Count(e => TraceAnalysis.IsRecoveredMiss(e, meta, events));
            if (misses > 0) sb.Append(misses).AppendLine(misses == 1
                ? " step marked *missed (recovered)* is a probe (`Capture.None`) that threw and was handled; it is not where the test failed."
                : " steps marked *missed (recovered)* are probes (`Capture.None`) that threw and were handled; they are not where the test failed.").AppendLine();
            // Runs of the same noise (probes that missed and were handled, a repeated log line) become one row,
            // so the table stays short and the failure is easy to find.
            var rows = new List<List<TraceEvent>>();
            // In a failed test, probes that passed say nothing about the failure: leave them out and count them.
            var quietProbes = failed ? events.Count(e => e.Kind != "error" && TraceAnalysis.IsNoise(e, meta, events)) : 0;
            if (quietProbes > 0)
                sb.Append(quietProbes).AppendLine(" probe steps (`Capture.None`) that passed are left out; the viewer and `wintrace summary` show every step.").AppendLine();
            foreach (var e in events)
            {
                if (quietProbes > 0 && e.Kind != "error" && TraceAnalysis.IsNoise(e, meta, events)) continue;
                var last = rows.Count > 0 ? rows[rows.Count - 1] : null;
                if (last != null && SameNoise(last[last.Count - 1], e, meta, events)) last.Add(e);
                else rows.Add(new List<TraceEvent> { e });
            }
            sb.AppendLine("| # | | Time | Duration | Group | Step | Target / message |").AppendLine("|---|---|---|---|---|---|---|");
            const int maxRows = 300, headRows = 50;
            // Each entry is a row, or a gap of rows left out (Gap > 0).
            var shown = new List<(List<TraceEvent>? Row, int Gap)>();
            var failIndex = step == null || !failed ? -1 : rows.FindIndex(r => r.Contains(step));
            if (failIndex >= 0 && rows.Count > 40)
            {
                // A failed test: the start, then the steps that led to the failure; the viewer and `wintrace summary`
                // have the rest. Earlier steps rarely explain a failure and cost an agent thousands of tokens.
                var from = Math.Max(5, failIndex - 24);
                var to = Math.Min(rows.Count - 1, failIndex + 10);
                foreach (var r in rows.Take(Math.Min(5, from))) shown.Add((r, 0));
                if (from > 5) shown.Add((null, from - 5));
                for (var i = from; i <= to; i++) shown.Add((rows[i], 0));
                if (to < rows.Count - 1) shown.Add((null, rows.Count - 1 - to));
            }
            else if (rows.Count <= maxRows) foreach (var r in rows) shown.Add((r, 0));
            else
            {
                foreach (var r in rows.Take(headRows)) shown.Add((r, 0));
                shown.Add((null, rows.Count - maxRows));
                foreach (var r in rows.Skip(rows.Count - (maxRows - headRows))) shown.Add((r, 0));
            }
            foreach (var (row, gap) in shown)
            {
                if (row == null)
                {
                    sb.Append("| ... | | | | | | ").Append(gap).AppendLine(gap == 1 ? " more row here; see the viewer or `wintrace summary` |" : " more rows here; see the viewer or `wintrace summary` |");
                    continue;
                }
                var e = row[0];
                var status = e.Kind == "log" ? "log" : e.Kind != "error" ? "ok"
                    : TraceAnalysis.IsRecoveredMiss(e, meta, events) ? "missed (recovered)" : failed ? "**FAIL**" : "recovered";
                if (e.Diagnostics != null && e.Diagnostics.TryGetValue("appResponding", out var hung) && hung == "no") status += ", app not responding";
                var target = e.Error != null ? (e.Target != null ? e.Target + " — " : "") + (e.CauseSeq is int cs ? $"(failed in #{cs}) " : "") + e.Error : e.Target;
                var seq = e.Seq.ToString(inv);
                var duration = e.Kind == "log" ? "" : Secs(e.DurationMs);
                var name = e.Name;
                if (row.Count > 1)
                {
                    var lastEvent = row[row.Count - 1];
                    seq += "–" + lastEvent.Seq.ToString(inv);
                    if (e.Kind != "log") duration = Secs(row.Sum(x => x.DurationMs));
                    if (e.Kind == "log") name += " (x" + row.Count + ")";
                    else
                    {
                        name = row.Count + " probes";
                        target = string.Join(", ", row.Select(x => x.Target ?? x.Name).Distinct().Take(5))
                            + (row.Select(x => x.Target ?? x.Name).Distinct().Count() > 5 ? ", ..." : "");
                    }
                }
                sb.Append("| ").Append(seq).Append(" | ").Append(status).Append(" | ").Append(Off(e)).Append(" | ")
                  .Append(duration).Append(" | ").Append(Cell(e.Group)).Append(" | ")
                  .Append(Cell(TraceAnalysis.Tag(e))).Append(Cell(name)).Append(" | ").Append(Cell(target)).AppendLine(" |");
            }
            sb.AppendLine();

            if (meta.Environment != null && meta.Environment.Count > 0)
            {
                sb.AppendLine("## Environment").AppendLine().AppendLine("| | |").AppendLine("|---|---|");
                foreach (var kv in meta.Environment) sb.Append("| ").Append(Cell(kv.Key)).Append(" | ").Append(Cell(kv.Value)).AppendLine(" |");
                sb.Append("| machine | ").Append(Cell(meta.Machine)).AppendLine(" |").Append("| OS | ").Append(Cell(meta.Os)).AppendLine(" |").AppendLine();
            }

            if (meta.PlaywrightTraces.Count > 0)
                sb.AppendLine("Web steps (`[web]`) come from the Playwright trace(s) stored in the zip under `playwright/`. For DOM snapshots, network and console, extract one and open it with `pwsh bin/<config>/<tfm>/playwright.ps1 show-trace <file>` or https://trace.playwright.dev.").AppendLine();

            if (traceFile != null)
                sb.AppendLine("## Dig further").AppendLine().AppendLine("```")
                  .Append("wintrace diagnose \"").Append(traceFile).AppendLine("\"")
                  .Append("wintrace inspect \"").Append(traceFile).AppendLine("\" --tree")
                  .Append("wintrace inspect \"").Append(traceFile).AppendLine("\" --extract screenshots --all")
                  .AppendLine("```");
            if (sizeLine != null) sb.AppendLine().Append("Trace size: ").AppendLine(sizeLine);
            return sb.ToString();
        }

        /// <summary>
        /// The exception text with runtime, driver and WinTrace frames left out (they are the same in every failure), so
        /// the frames of the test code stand out. The count of frames left out is kept.
        /// </summary>
        internal static string UserFrames(string detail)
        {
            var lines = detail.Replace("\r\n", "\n").Split('\n');
            var sb = new StringBuilder();
            var skipped = 0;
            foreach (var line in lines)
            {
                var t = line.TrimStart();
                if (t.StartsWith("at ", StringComparison.Ordinal) && FrameworkFrames.Any(p => t.StartsWith("at " + p, StringComparison.Ordinal))) { skipped++; continue; }
                sb.AppendLine(line);
            }
            if (skipped > 0) sb.Append("   (").Append(skipped).Append(skipped == 1 ? " frame" : " frames").Append(" of System, Microsoft, Selenium/Appium and WinTrace left out)");
            return sb.ToString().TrimEnd();
        }

        static readonly string[] FrameworkFrames = { "System.", "Microsoft.", "OpenQA.", "WinTrace.", "NUnit.", "Xunit.", "Castle." };

        static string StripType(string error)
        {
            var i = error.IndexOf(": ", StringComparison.Ordinal);
            var rest = i > 0 && error.Substring(0, i).IndexOf(' ') < 0 ? error.Substring(i + 2) : error;
            return rest.Length > 80 ? rest.Substring(0, 80) : rest;
        }

        /// <summary>True when <paramref name="next"/> repeats the noise of <paramref name="prev"/>: both are probes that
        /// missed and were handled, or both are the same log line.</summary>
        static bool SameNoise(TraceEvent prev, TraceEvent next, TraceMetadata meta, IReadOnlyList<TraceEvent> events)
        {
            if (prev.Group != next.Group || prev.Origin != next.Origin || prev.Component != next.Component) return false;
            if (prev.Kind == "log" && next.Kind == "log") return prev.Name == next.Name && prev.ScreenshotAfter == null && next.ScreenshotAfter == null;
            return TraceAnalysis.IsRecoveredMiss(prev, meta, events) && TraceAnalysis.IsRecoveredMiss(next, meta, events);
        }
    }
}
