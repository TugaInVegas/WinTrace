using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WinTrace
{
    /// <summary>
    /// Why a test failed and what to change, worked out from the trace alone: the short answer an AI agent or a person
    /// reads first, before the steps, screenshots and full UI tree. See <see cref="TraceAnalysis.Diagnose"/>.
    /// </summary>
    public sealed class Diagnosis
    {
        /// <summary>"passed", "failed" or "aborted".</summary>
        public string Outcome { get; set; } = "";
        /// <summary>
        /// A stable code: locator-typo, element-ambiguous, element-disabled, element-offscreen, element-not-interactable,
        /// timing, stale-element, element-missing, other-window, no-effect, app-busy, app-crashed, driver-lost,
        /// environment, no-locator, assertion, web-step, step-error, aborted, passed, unknown.
        /// </summary>
        public string Cause { get; set; } = "unknown";
        /// <summary>"high", "medium" or "low": how sure the cause is.</summary>
        public string Confidence { get; set; } = "low";
        /// <summary>One sentence: what went wrong.</summary>
        public string Summary { get; set; } = "";
        /// <summary>One sentence: what to change or check first.</summary>
        public string Fix { get; set; } = "";
        /// <summary>The step to look at, if any.</summary>
        public int? StepSeq { get; set; }
        public string? StepName { get; set; }
        public string? Target { get; set; }
        public string? Group { get; set; }
        /// <summary>The child trace's component the step comes from (<see cref="TraceEvent.Component"/>), if any.</summary>
        public string? Component { get; set; }
        /// <summary>Where the test code issued the step (innermost user frame first), when recorded.</summary>
        public string? Location { get; set; }
        /// <summary>The exception type, such as NoSuchElementException, when it can be read from the error.</summary>
        public string? ErrorType { get; set; }
        /// <summary>The first line of the error, cut to about 400 characters.</summary>
        public string? Error { get; set; }
        /// <summary>Short facts that support the cause, most telling first.</summary>
        public List<string> Evidence { get; set; } = new List<string>();
        /// <summary>The edit that fixes a mistyped or renamed locator, when the cause is a locator one.</summary>
        public LocatorFix? LocatorFix { get; set; }
        /// <summary>
        /// The part of the UI tree that matters, one element per line with refs such as <c>e12</c> (empty when no UI tree
        /// was captured). Built with <see cref="TraceAnalysis.FocusedTree"/>.
        /// </summary>
        public string Ui { get; set; } = "";
        /// <summary>Elements in the whole captured UI tree (0 when none was captured).</summary>
        public int UiElements { get; set; }
        /// <summary>Path inside the trace of the screenshot taken at the failure, if any.</summary>
        public string? Screenshot { get; set; }
        /// <summary>The seq of the step whose capture (screenshot, UI tree) is used, when it is not <see cref="StepSeq"/>.</summary>
        public int? CapturedBySeq { get; set; }

        /// <summary>Compact plain text, about 100 to 300 tokens plus the UI part; the CLI's <c>wintrace diagnose</c>.</summary>
        public string ToText()
        {
            var sb = new StringBuilder();
            var head = Outcome.ToUpperInvariant();
            if (StepSeq is int seq)
            {
                head += $"  step #{seq} {(Component != null ? "[" + Component + "] " : "")}{StepName}{(Target != null ? " " + Target : "")}";
                if (Group != null) head += $"  (group: {Group})";
            }
            sb.AppendLine(head);
            if (Location != null) sb.Append("Code:     ").AppendLine(Location);
            sb.Append("Cause:    ").Append(Cause).Append(" (").Append(Confidence).Append(") - ").AppendLine(Summary);
            if (Fix.Length > 0) sb.Append("Fix:      ").AppendLine(Fix);
            if (Error != null) sb.Append("Error:    ").AppendLine(ErrorType != null && !Regex.IsMatch(Error, @"^[\w.`]+: ") ? ErrorType + ": " + Error : Error);
            foreach (var e in Evidence) sb.Append("Seen:     ").AppendLine(e);
            if (Ui.Length > 0)
            {
                sb.Append("UI at the failure (").Append(UiElements).AppendLine(" elements; the part that matters):");
                sb.Append(Ui);
                if (!Ui.EndsWith("\n", StringComparison.Ordinal)) sb.AppendLine();
            }
            return sb.ToString();
        }
    }

    /// <summary>The smallest edit that fixes a locator that found nothing because of a typo or a renamed element.</summary>
    public sealed class LocatorFix
    {
        /// <summary>Where the test code issued the step (first frame of the call site), when recorded: where to edit.</summary>
        public string? CallSite { get; set; }
        /// <summary>The locator as recorded, such as <c>By.AccessibilityId: btnSav</c>.</summary>
        public string Old { get; set; } = "";
        /// <summary>A locator for the element that was meant, in Appium C# syntax, checked against the UI tree.</summary>
        public string New { get; set; } = "";
        /// <summary>The value to look for in the code, such as <c>btnSav</c>.</summary>
        public string OldValue { get; set; } = "";
        /// <summary>The value to put instead, such as <c>btnSave</c> (the element's AutomationId or Name).</summary>
        public string NewValue { get; set; } = "";
        /// <summary>Which property <see cref="NewValue"/> is: "AutomationId" or "Name".</summary>
        public string Property { get; set; } = "";
        /// <summary>True when the new value matches only that element in the captured UI tree.</summary>
        public bool Unique { get; set; }
        /// <summary>How many elements the new value matches.</summary>
        public int Matches { get; set; }
        /// <summary>0..1: how close the old value is to the new one.</summary>
        public double Score { get; set; }
    }

    public static partial class TraceAnalysis
    {
        /// <summary>Default size of <see cref="Diagnosis.Ui"/>, in characters (about 600 tokens).</summary>
        public const int DefaultUiChars = 2400;

        static readonly Regex ErrorTypePattern = new Regex(@"^\s*(?:[\w]+\.)*(?<t>\w*(?:Exception|Error))\b");

        static bool Has(string text, params string[] parts) =>
            parts.Any(p => text.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);

        static bool IsDriverLost(string t) => Has(t, "session is either terminated or not started", "invalid session id", "no such session",
            "No connection could be made", "actively refused", "Connection refused", "session not created",
            "null response was thrown sending an HTTP request", "remote WebDriver server for URL", "Session timed out or not found");
        static bool IsStale(string t) => Has(t, "stale element", "StaleElementReference");
        static bool IsNotInteractable(string t) => Has(t, "not interactable", "ElementNotInteractable", "ElementNotVisible",
            "element not visible", "click intercepted", "not clickable", "ElementClickIntercepted");
        static bool IsNotFound(string t) => Has(t, "could not be located", "NoSuchElement", "no such element", "Unable to find",
            "not found", "WebDriverTimeoutException", "Timed out after", "TimeoutException", "timed out", "Timeout");

        /// <summary>
        /// Why the test failed and what to change, from the trace alone: a cause code with a one-sentence summary and fix,
        /// the exact edit for a mistyped locator, the facts that support it, and only the part of the UI tree that
        /// matters (<paramref name="uiChars"/> characters at most). The first thing to read about a failure.
        /// </summary>
        public static Diagnosis Diagnose(TraceMetadata meta, IReadOnlyList<TraceEvent> events, Func<string, byte[]?> resource,
            int uiChars = DefaultUiChars)
        {
            resource = TraceResources.Resolver(resource);
            var failed = IsFailed(meta, events);
            var aborted = meta.Outcome == "aborted";
            var d = new Diagnosis { Outcome = aborted ? "aborted" : failed ? "failed" : "passed" };
            if (!failed && !aborted)
            {
                var recovered = StepErrors(events).Count;
                d.Cause = "passed";
                d.Confidence = "high";
                d.Summary = recovered == 0 ? "The test passed." : $"The test passed with {recovered} recovered step error(s).";
                return d;
            }

            var step = FailureStep(meta, events, out var outside);
            if (step == null)
            {
                d.Cause = aborted ? "aborted" : meta.FailureMessage != null ? "assertion" : "unknown";
                d.Summary = aborted ? "The run stopped before any step was recorded." : "No steps were recorded" + (meta.FailureMessage != null ? ": " + meta.FailureMessage : ".");
                d.Fix = "Check the test's setup (app start, driver session): it failed before the first traced step.";
                foreach (var w in EnvironmentWarnings(meta)) d.Evidence.Add(w);
                return d;
            }

            var detailFrom = step.CauseSeq is int c ? events.FirstOrDefault(e => e.Seq == c) ?? step : step;
            var captured = CaptureFor(step, events);
            d.StepSeq = step.Seq; d.StepName = step.Name; d.Target = step.Target; d.Group = step.Group; d.Component = step.Component;
            d.Location = detailFrom.Location ?? step.Location;
            if (captured != step) d.CapturedBySeq = captured.Seq;
            d.Screenshot = captured.ScreenshotAfter ?? captured.ScreenshotBefore;
            var errorText = (detailFrom.Error ?? "") + "\n" + (detailFrom.ErrorDetail ?? "");
            if (!outside)
            {
                d.Error = FirstLine(detailFrom.Error ?? detailFrom.ErrorDetail);
                var m = ErrorTypePattern.Match(detailFrom.ErrorDetail ?? detailFrom.Error ?? "");
                if (m.Success) d.ErrorType = m.Groups["t"].Value;
            }

            byte[]? snapBytes = captured.Snapshot == null ? null : resource(captured.Snapshot);
            var tree = ParseTree(snapBytes == null ? null : Encoding.UTF8.GetString(snapBytes));
            d.UiElements = tree.Count;
            var diag = step.Diagnostics ?? captured.Diagnostics ?? new Dictionary<string, string>();
            string? Diag(string k) => diag.TryGetValue(k, out var v) ? v : null;
            var previous = events.Where(e => e.Seq < step.Seq && e.Kind != "log").OrderByDescending(e => e.Seq).FirstOrDefault();
            var prevUnchanged = previous?.Diagnostics != null && previous.Diagnostics.TryGetValue("screen", out var ps) && ps == "unchanged";
            var otherWindows = tree.Where(e => e.Tag == "ProcessWindow").ToList();
            var cpu = ParsePercent(Diag("appCpu"));
            var marks = new Dictionary<UiElement, string>();
            // Other steps had screenshots or UI trees but this failure has none: the driver could not take them.
            var noCapture = step.Origin != "web" && !outside && captured.ScreenshotAfter == null && captured.ScreenshotBefore == null && captured.Snapshot == null
                && events.Any(e => e.Origin != "web" && e.Component == step.Component && (e.ScreenshotAfter != null || e.Snapshot != null));

            // Facts worth a line whatever the cause.
            var blocking = EnvironmentWarnings(meta).Where(w => w.Contains("lock screen") || w.Contains("non-interactive")).ToList();
            foreach (var w in blocking) d.Evidence.Add(w);
            if (Diag("appRunning") == "no") d.Evidence.Add("the app process had exited");
            if (Diag("appResponding") == "no") d.Evidence.Add("the app window was not responding");
            if (cpu >= 90) d.Evidence.Add($"app CPU {cpu}% during the step (busy)");
            if (otherWindows.Count > 0)
                d.Evidence.Add($"{otherWindows.Count} other window(s) of the app open: " + string.Join(", ", otherWindows.Take(3).Select(w => "\"" + Cut(w.Name ?? "", 40) + "\"")));
            foreach (var w in otherWindows) marks[w] = "<- other window of the app";
            if (step.Component != null)
                d.Evidence.Add($"the step is in the child trace of {step.Component}" + (meta.Children.FirstOrDefault(c => c.Component == step.Component
                    && step.Seq >= c.FirstSeq && step.Seq <= c.LastSeq) is ChildTraceRef cr ? $" (\"{Cut(cr.Title, 60)}\"" + (cr.ParentSeq is int runBy ? $", run by step #{runBy})" : ")") : ""));
            // A child trace that failed outside its steps (an assertion) under this step: its message explains the error.
            foreach (var ch in meta.Children.Where(c => c.Outcome == "failed" && c.FailureMessage != null && c.Errors == 0
                         && (c.ParentSeq == step.Seq || (step.CauseSeq is int cs && c.ParentSeq == cs))).Take(1))
                d.Evidence.Add($"the child trace of {ch.Component} failed: " + Cut(FirstLine(ch.FailureMessage)!, 160));
            if (noCapture) d.Evidence.Add("no screenshot or UI tree could be taken at the failure, though earlier steps have them");
            // Browser errors and failed requests just before a failure often explain it.
            foreach (var log in events.Where(e => e.Kind == "log" && e.Origin == "web" && e.Seq < step.Seq
                         && (e.Start >= step.Start.AddSeconds(-15)) && (e.Name.StartsWith("console.error", StringComparison.Ordinal)
                             || e.Name.StartsWith("HTTP 5", StringComparison.Ordinal) || e.Name.StartsWith("HTTP 4", StringComparison.Ordinal)
                             || e.Name.StartsWith("request failed", StringComparison.Ordinal)))
                         .OrderByDescending(e => e.Seq).Take(2))
                d.Evidence.Add("browser, just before: " + Cut(log.Name, 160));

            var locator = !outside && step.Kind == "error" ? GuessLocator(detailFrom, events) : null;
            var want = LocatorValue(locator);
            var similar = locator != null ? FindSimilar(tree, locator, 3, 0.5) : Array.Empty<SimilarElement>();
            var exact = similar.Where(s => s.Score >= 1).ToList();
            var best = similar.FirstOrDefault(s => s.Score < 1);
            foreach (var s in similar.Where(x => x.Score >= 0.7))
                if (!marks.ContainsKey(s.Element)) marks[s.Element] = s.Score >= 1 ? "<- matches the locator" : $"<- {s.Score * 100:0}% match";

            void Set(string cause, string confidence, string summary, string fix)
            {
                d.Cause = cause; d.Confidence = confidence; d.Summary = summary; d.Fix = fix;
            }

            var lookupError = IsNotFound(errorText) || IsNotInteractable(errorText);
            if (aborted)
            {
                var stuck = Diag("appResponding") == "no";
                Set("aborted", "medium", OutsideStepsText(meta, events) + (outside ? "." : $"; it was in step #{step.Seq}."),
                    stuck ? "The app had stopped responding: look for a hang in the app, then rerun."
                          : "The test process ended early (killed, crashed or timed out): check the runner's timeout and logs around the last step.");
            }
            else if (outside)
            {
                Set("assertion", "high", "Every traced step passed; the test failed after them" + (meta.FailureMessage != null ? ": " + Cut(FirstLine(meta.FailureMessage)!, 200) : "."),
                    "Compare the assertion's expected value with the last screenshot; wrap UI reads used by checks in steps so they are traced.");
                d.Error = meta.FailureMessage == null ? null : Cut(FirstLine(meta.FailureMessage)!, 200);
            }
            else if (step.Origin == "web")
            {
                var pw = step.Diagnostics != null && step.Diagnostics.TryGetValue(PlaywrightTrace.TraceFileKey, out var file) ? file
                    : meta.PlaywrightTraces.FirstOrDefault()?.File;
                Set("web-step", "medium", $"The web step #{step.Seq} {step.Name} failed in the Playwright part of the test.",
                    "Read the error; for the DOM, network and console open the Playwright trace" + (pw != null ? $" ({pw} in the zip) with npx playwright show-trace." : "."));
            }
            else if (IsDriverLost(errorText) || (noCapture && lookupError))
                Set("driver-lost", "high", "The connection to the UI driver (WinAppDriver or Appium) was lost or the session had ended.",
                    "Not a locator problem: check that the driver is running and that no earlier step or teardown closed the session or the app.");
            else if (Diag("appRunning") == "no")
                Set("app-crashed", "high", "The app process had exited when the step failed.",
                    "Look for a crash in the app (its log, Windows Event Viewer) at this point; the test code may be fine.");
            else if (blocking.Count > 0)
                Set("environment", "high", "The desktop was locked or not interactive, so UI automation could not reach the app.",
                    "Run on an unlocked, interactive desktop (keep the Remote Desktop window open or use auto-logon); the test code may be fine.");
            else if (IsStale(errorText))
                Set("stale-element", "high", "The element was found earlier, but the app rebuilt it before this step used it.",
                    "Find the element again right before using it instead of keeping the reference.");
            else if (Diag("appResponding") == "no")
                Set("app-busy", "high", "The app window was not responding, so the lookup could not get an answer.",
                    "Wait for the app to finish (a busy or progress indicator) before this step, or check why the app hangs here.");
            else if (locator == null && lookupError)
                Set("no-locator", "low", "A lookup failed, but no locator was recorded for this step.",
                    "Pass the locator as the step target, e.g. Step(\"click\", by.ToString(), ...), so WinTrace can match it against the UI.");
            else if (locator != null && tree.Count == 0)
                Set("element-missing", "low", $"No element was found for {Quote(want)}, and no UI tree was captured to check why.",
                    "Look at the screenshot at the failure; keep UI trees on failure (the default) to get a precise cause.");
            else if (locator != null && exact.Count > 0)
                DiagnosePresent(d, exact, best, want, errorText, Set);
            else if (locator != null && best != null && best.Score >= 0.75)
            {
                var fix = MakeLocatorFix(best, want, locator, d.Location, tree);
                d.LocatorFix = fix;
                Set("locator-typo", best.Score >= 0.85 && fix.Unique ? "high" : "medium",
                    $"No element has {Quote(want)}; the closest is {Short(best.Element)} ({best.Score * 100:0}% alike).",
                    $"Replace {Quote(fix.OldValue)} with {Quote(fix.NewValue)}" + (fix.CallSite != null ? " in " + fix.CallSite : "")
                    + (fix.Unique ? $" ({fix.New} is unique in this window)." : $"; it matches {fix.Matches} elements, so use {fix.New}."));
            }
            else if (locator != null && otherWindows.Count > 0)
                Set("other-window", "medium", $"{Quote(want)} is not in the window the driver searched, and the app had another window open ({Quote(otherWindows[0].Name ?? "")}).",
                    "Handle or switch to that window (a dialog or popup may be in the way) before this step.");
            else if (locator != null && prevUnchanged)
                Set("no-effect", "medium", $"{Quote(want)} never appeared: the previous step #{previous!.Seq} {previous.Name} did not change the screen.",
                    $"Check step #{previous.Seq}: wait for its control to be ready before acting, or target a different element.");
            else if (locator != null && cpu >= 90)
                Set("app-busy", "medium", $"{Quote(want)} was not found while the app was busy (CPU {cpu}%).",
                    "Wait for the app to finish loading before this step.");
            else if (locator != null && lookupError)
                Set("element-missing", "medium", $"No element in the UI is or resembles {Quote(want)}.",
                    "The screen may not be the one the test expects (another page or tab, or the step that shows it did not run): look at the screenshot at the failure.");
            else
                Set("step-error", "medium", $"Step #{step.Seq} {step.Name} threw {(d.ErrorType ?? "an error")}.",
                    d.Location != null ? $"Read the error and the code at {FirstFrame(d.Location)}." : "Read the error and the code of this step.");

            if (prevUnchanged && d.Cause is "element-missing" or "no-effect" or "timing" or "other-window" or "element-disabled" or "app-busy" or "no-locator")
                d.Evidence.Add($"the previous step #{previous!.Seq} {previous.Name}{(previous.Target != null ? " " + previous.Target : "")} left the screen unchanged");

            // What to show of the UI: the matches, else the focused element, so the tree is never sent whole.
            if (tree.Count > 0)
            {
                if (marks.Count == 0 || marks.Keys.All(k => k.Tag == "ProcessWindow"))
                    foreach (var f in tree.Where(e => e.HasKeyboardFocus == true).Take(1)) marks[f] = "<- has keyboard focus";
                d.Ui = FocusedTree(tree, marks, uiChars);
            }
            if (d.Evidence.Count > 5) d.Evidence.RemoveRange(5, d.Evidence.Count - 5);
            return d;
        }

        static void DiagnosePresent(Diagnosis d, List<SimilarElement> exact, SimilarElement? best, string want, string errorText,
            Action<string, string, string, string> set)
        {
            var el = exact[0].Element;
            var loc = exact[0].Locator;
            if (exact.Count > 1 || (loc != null && !loc.Unique && loc.Matches > 1))
            {
                var n = Math.Max(exact.Count, loc?.Matches ?? 0);
                set("element-ambiguous", "medium", $"{Quote(want)} matches {n} elements, so the lookup may have taken the wrong one.",
                    loc != null && loc.Unique ? $"Use a locator that matches only the one you mean, such as {loc.Locator}." : "Scope the lookup to the container of the element you mean (FindElement(parent).FindElement(child)).");
            }
            else if (el.IsEnabled == false)
                set("element-disabled", "high", $"{Short(el)} was in the UI but disabled.",
                    "Wait until it is enabled (an earlier input or a load may not have finished) before acting on it.");
            else if (el.IsOffscreen == true)
                set("element-offscreen", "high", $"{Short(el)} was in the UI but off screen.",
                    "Scroll it into view, or maximize the window, before acting on it.");
            else if (IsNotInteractable(errorText))
                set("element-not-interactable", "medium", $"{Short(el)} was found but could not be used (covered, hidden or not ready).",
                    "Wait for it to be visible and enabled, and close anything covering it, before acting.");
            else
                set("timing", "high", $"{Short(el)} was in the UI when the failure was captured, so it appeared after the lookup gave up.",
                    "Wait for the element (an explicit wait with a longer timeout) instead of looking it up once.");
        }

        static LocatorFix MakeLocatorFix(SimilarElement best, string want, string locator, string? location, IReadOnlyList<UiElement> tree)
        {
            var el = best.Element;
            var byId = Similarity(want.ToLowerInvariant(), el.AutomationId) >= Similarity(want.ToLowerInvariant(), el.Name);
            var value = (byId ? el.AutomationId : el.Name) ?? "";
            var all = tree.Where(e => e.Tag != "ProcessWindow").ToList();
            var matches = all.Count(e => byId ? e.AutomationId == value : e.Name == value);
            var code = byId ? $"MobileBy.AccessibilityId(\"{value}\")" : $"By.Name(\"{value}\")";
            if (matches > 1 && best.Locator != null && best.Locator.Unique) code = best.Locator.Locator;
            return new LocatorFix
            {
                CallSite = location == null ? null : FirstFrame(location),
                Old = locator, New = code, OldValue = want, NewValue = value, Property = byId ? "AutomationId" : "Name",
                Unique = matches == 1, Matches = matches, Score = Math.Round(best.Score, 2)
            };
        }

        /// <summary>
        /// The part of a UI tree around some elements: each one with its ancestors, a few siblings either side and its
        /// first children, one element per line with a ref (<c>e12</c> is the 13th element of the tree), states such as
        /// <c>[disabled]</c>, and the mark given for it. Runs of elements left out show as <c>... N more</c>. Shrinks the
        /// siblings and children shown until it fits in <paramref name="maxChars"/>. With no elements to focus on, shows
        /// the top of the tree.
        /// </summary>
        public static string FocusedTree(IReadOnlyList<UiElement> tree, IReadOnlyDictionary<UiElement, string> marks, int maxChars = DefaultUiChars)
        {
            if (tree.Count == 0) return "";
            var children = new Dictionary<UiElement, List<UiElement>>();
            foreach (var e in tree)
                if (e.Parent != null)
                {
                    if (!children.TryGetValue(e.Parent, out var l)) children[e.Parent] = l = new List<UiElement>();
                    l.Add(e);
                }
            List<UiElement> Kids(UiElement e) => children.TryGetValue(e, out var l) ? l : new List<UiElement>();
            var root = tree[0];
            var focus = marks.Keys.Where(k => k.Tag != "ProcessWindow").ToList();

            string Render(int siblings, int kids, int topLevel)
            {
                var keep = new HashSet<UiElement> { root };
                foreach (var w in marks.Keys.Where(k => k.Tag == "ProcessWindow")) keep.Add(w);
                foreach (var k in Kids(root).Take(topLevel)) keep.Add(k);
                foreach (var f in focus)
                {
                    for (var p = f; p != null; p = p.Parent) keep.Add(p);
                    if (f.Parent != null)
                    {
                        var sib = Kids(f.Parent);
                        var i = sib.IndexOf(f);
                        for (var j = Math.Max(0, i - siblings); j <= Math.Min(sib.Count - 1, i + siblings); j++) keep.Add(sib[j]);
                    }
                    foreach (var k in Kids(f).Take(kids)) keep.Add(k);
                }
                var sb = new StringBuilder();
                void Visit(UiElement e, int level)
                {
                    // Unnamed containers on the way to a focus element add depth and tokens but no meaning: skip their line.
                    var shown = Kids(e).Where(keep.Contains).ToList();
                    var silent = e != root && !marks.ContainsKey(e) && string.IsNullOrEmpty(e.Name) && string.IsNullOrEmpty(e.AutomationId)
                        && shown.Count == 1 && Kids(e).Count == 1;
                    if (!silent) { sb.Append(' ', level * 2).AppendLine(Line(e, marks.TryGetValue(e, out var m) ? m : null)); level++; }
                    var all = Kids(e);
                    var skipped = 0;
                    foreach (var k in all)
                    {
                        if (!keep.Contains(k)) { skipped++; continue; }
                        if (skipped > 0) { sb.Append(' ', level * 2).Append("... ").Append(skipped).AppendLine(" more"); skipped = 0; }
                        Visit(k, level);
                    }
                    // Left-out children are counted after shown ones, and under a focus element; elsewhere the count is noise.
                    if (skipped > 0 && (shown.Count > 0 || marks.ContainsKey(e)))
                        sb.Append(' ', level * 2).Append("... ").Append(skipped).AppendLine(shown.Count > 0 ? " more" : skipped == 1 ? " child" : " children");
                }
                Visit(root, 0);
                return sb.ToString();
            }

            var top = focus.Count == 0 ? 25 : 6;
            string text = "";
            foreach (var (s, k, t) in new[] { (3, 4, top), (2, 3, top), (1, 2, Math.Min(top, 4)), (1, 0, 0), (0, 0, 0) })
            {
                text = Render(s, k, t);
                if (text.Length <= maxChars) return text;
            }
            // Still too big (very deep, or many focus elements): the focus lines first, then as many of their nearest
            // ancestors as fit, so what matters is never cut.
            var lines = text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            var keepLine = new bool[lines.Count];
            var used = 0;
            var focusLines = Enumerable.Range(0, lines.Count).Where(i => lines[i].Contains("  <- ")).ToList();
            foreach (var i in focusLines) { keepLine[i] = true; used += lines[i].Length + 1; }
            for (var up = 1; up < lines.Count; up++)
            {
                var added = false;
                foreach (var i in focusLines)
                {
                    // The ancestor `up` levels above: the nearest earlier line indented less.
                    var indent = lines[i].Length - lines[i].TrimStart().Length;
                    var j = i;
                    for (var level = 0; level < up && j > 0; )
                    {
                        j--;
                        var ji = lines[j].Length - lines[j].TrimStart().Length;
                        if (ji < indent) { indent = ji; level++; }
                    }
                    if (j == i || keepLine[j] || used + lines[j].Length + 1 > maxChars - 12) continue;
                    keepLine[j] = true; used += lines[j].Length + 1; added = true;
                }
                if (!added) break;
            }
            var sbCut = new StringBuilder();
            var gap = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (keepLine[i]) { sbCut.AppendLine(lines[i]); gap = false; }
                else if (!gap && sbCut.Length + 4 <= maxChars) { sbCut.AppendLine("..."); gap = true; }
            }
            var result = sbCut.ToString();
            return result.Length <= maxChars ? result : result.Substring(0, Math.Max(0, result.LastIndexOf('\n', Math.Max(0, maxChars - 1)) + 1));
        }

        static string Line(UiElement e, string? mark)
        {
            var sb = new StringBuilder();
            sb.Append('e').Append(e.Index).Append(' ').Append(e.Tag);
            if (!string.IsNullOrEmpty(e.Name)) sb.Append(" \"").Append(Cut(e.Name!, 40)).Append('"');
            if (!string.IsNullOrEmpty(e.AutomationId)) sb.Append(" id=").Append(Cut(e.AutomationId!, 40));
            if (string.IsNullOrEmpty(e.Name) && string.IsNullOrEmpty(e.AutomationId) && !string.IsNullOrEmpty(e.ClassName))
                sb.Append(" class=").Append(Cut(e.ClassName!, 40));
            if (e.IsEnabled == false) sb.Append(" [disabled]");
            if (e.IsOffscreen == true && e.Tag != "ProcessWindow") sb.Append(" [offscreen]");
            if (e.HasKeyboardFocus == true) sb.Append(" [focused]");
            if (mark != null) sb.Append("  ").Append(mark);
            return sb.ToString();
        }

        static string Short(UiElement e)
        {
            var s = e.Tag;
            if (!string.IsNullOrEmpty(e.Name)) s += " \"" + Cut(e.Name!, 40) + "\"";
            if (!string.IsNullOrEmpty(e.AutomationId)) s += " id=" + Cut(e.AutomationId!, 40);
            return s + " (e" + e.Index + ")";
        }

        static string Quote(string s) => "\"" + Cut(s, 60) + "\"";

        static string Cut(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        static string? FirstLine(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var line = s!.Trim().Split('\n')[0].Trim();
            return Cut(line, 400);
        }

        static string FirstFrame(string location)
        {
            var i = location.IndexOf(" ←", StringComparison.Ordinal);
            return i > 0 ? location.Substring(0, i).Trim() : location.Trim();
        }

        static int ParsePercent(string? s) =>
            s != null && int.TryParse(s.TrimEnd('%', ' '), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;
    }
}
