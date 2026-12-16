using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using WinTrace;
using Xunit;

public class DiagnosisTests
{
    const string NotFound = "NoSuchElementException: An element could not be located on the page using the given search parameters.";
    static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    sealed class Case
    {
        public string Outcome = "failed";
        public string? FailureMessage;
        public string? Target = "By.AccessibilityId: btnSave";
        public string Error = NotFound;
        public string? Detail = UiTreeFixture.NotFoundDetail;
        public UiTreeFixture.Options? Tree = new UiTreeFixture.Options();
        public bool Screenshot = true;
        public Dictionary<string, string>? Diagnostics;
        public Dictionary<string, string>? PreviousDiagnostics;
        public Dictionary<string, string>? Environment;
        public bool FailInStep = true;
        public string? Origin;
        public List<TraceEvent> Extra = new List<TraceEvent>();
    }

    static Diagnosis Run(Case c, int uiChars = TraceAnalysis.DefaultUiChars)
    {
        var (meta, events, res) = Build(c);
        return TraceAnalysis.Diagnose(meta, events, id => res.TryGetValue(id, out var b) ? b : null, uiChars);
    }

    static (TraceMetadata, List<TraceEvent>, Dictionary<string, byte[]>) Build(Case c)
    {
        var res = new Dictionary<string, byte[]>();
        var meta = new TraceMetadata { Title = "Edit order", Started = T0, Outcome = c.Outcome, FailureMessage = c.FailureMessage, Environment = c.Environment ?? new Dictionary<string, string>() };
        var events = new List<TraceEvent>
        {
            new TraceEvent { Seq = 1, Kind = "action", Name = "click", Target = "By.AccessibilityId: btnOpen", Start = T0.AddSeconds(1), DurationMs = 200,
                ScreenshotAfter = "resources/first.png", Diagnostics = c.PreviousDiagnostics },
        };
        res["resources/first.png"] = new byte[] { 1 };
        events.AddRange(c.Extra);
        var step = new TraceEvent
        {
            Seq = 10, Kind = c.FailInStep ? "error" : "action", Name = "click", Target = c.Target, Start = T0.AddSeconds(5), DurationMs = 5000,
            Group = "Save", Location = "OrderPage.cs:45 ← EditOrderTests.cs:31", Diagnostics = c.Diagnostics, Origin = c.Origin
        };
        if (c.FailInStep) { step.Error = c.Error; step.ErrorDetail = c.Detail; }
        if (c.Tree != null) { step.Snapshot = "snapshots/s.xml"; res[step.Snapshot] = Encoding.UTF8.GetBytes(UiTreeFixture.Build(c.Tree)); }
        if (c.Screenshot) { step.ScreenshotAfter = "resources/fail.png"; res[step.ScreenshotAfter] = new byte[] { 2 }; }
        events.Add(step);
        return (meta, events, res);
    }

    [Fact]
    public void Mistyped_locator_gets_the_exact_edit()
    {
        var d = Run(new Case { Target = "By.AccessibilityId: btnSav" });
        Assert.Equal("locator-typo", d.Cause);
        Assert.Equal("high", d.Confidence);
        var f = d.LocatorFix!;
        Assert.Equal("btnSav", f.OldValue);
        Assert.Equal("btnSave", f.NewValue);
        Assert.Equal("AutomationId", f.Property);
        Assert.Equal("OrderPage.cs:45", f.CallSite);
        Assert.True(f.Unique);
        Assert.Equal("MobileBy.AccessibilityId(\"btnSave\")", f.New);
        Assert.Contains("Replace \"btnSav\" with \"btnSave\" in OrderPage.cs:45", d.Fix);
        Assert.Contains("id=btnSave  <- 86% match", d.Ui);
        Assert.Equal(10, d.StepSeq);
        Assert.Equal("NoSuchElementException", d.ErrorType);
    }

    [Fact]
    public void Mistyped_name_is_fixed_by_name()
    {
        var d = Run(new Case { Target = "By.Name: Refresch" });
        Assert.Equal("locator-typo", d.Cause);
        Assert.Equal("Name", d.LocatorFix!.Property);
        Assert.Equal("Refresh", d.LocatorFix.NewValue);
        Assert.Equal("By.Name(\"Refresh\")", d.LocatorFix.New);
    }

    [Fact]
    public void Element_present_at_capture_means_timing()
    {
        var d = Run(new Case());
        Assert.Equal("timing", d.Cause);
        Assert.Contains("<- matches the locator", d.Ui);
        Assert.Null(d.LocatorFix);
    }

    [Fact]
    public void Disabled_and_offscreen_elements_are_told_apart()
    {
        var disabled = Run(new Case { Tree = new UiTreeFixture.Options { SaveEnabled = false } });
        Assert.Equal("element-disabled", disabled.Cause);
        Assert.Contains("[disabled]", disabled.Ui);
        var off = Run(new Case { Tree = new UiTreeFixture.Options { SaveOffscreen = true } });
        Assert.Equal("element-offscreen", off.Cause);
    }

    [Fact]
    public void Locator_matching_several_elements_is_ambiguous()
    {
        var d = Run(new Case { Tree = new UiTreeFixture.Options { DuplicateSave = true } });
        Assert.Equal("element-ambiguous", d.Cause);
        Assert.Contains("matches 2 elements", d.Summary);
    }

    [Fact]
    public void Missing_element_with_a_dialog_open_points_at_the_dialog()
    {
        var d = Run(new Case { Target = "By.Name: Export to spreadsheet", Tree = new UiTreeFixture.Options { Dialog = "Unsaved changes" } });
        Assert.Equal("other-window", d.Cause);
        Assert.Contains("Unsaved changes", d.Summary);
        Assert.Contains("<- other window of the app", d.Ui);
    }

    [Fact]
    public void Missing_element_after_a_step_that_changed_nothing_is_no_effect()
    {
        var d = Run(new Case { Target = "By.Name: Export to spreadsheet", PreviousDiagnostics = new Dictionary<string, string> { ["screen"] = "unchanged" } });
        Assert.Equal("no-effect", d.Cause);
        Assert.Contains("#1 click", d.Summary);
        Assert.Contains(d.Evidence, e => e.Contains("left the screen unchanged"));
    }

    [Fact]
    public void Missing_element_with_nothing_similar()
    {
        var d = Run(new Case { Target = "By.Name: Export to spreadsheet" });
        Assert.Equal("element-missing", d.Cause);
        Assert.Null(d.LocatorFix);
    }

    [Fact]
    public void App_state_comes_before_the_locator()
    {
        Assert.Equal("app-busy", Run(new Case { Target = "By.AccessibilityId: btnSav", Diagnostics = new Dictionary<string, string> { ["appResponding"] = "no" } }).Cause);
        Assert.Equal("app-crashed", Run(new Case { Diagnostics = new Dictionary<string, string> { ["appRunning"] = "no" } }).Cause);
        Assert.Equal("app-busy", Run(new Case { Target = "By.Name: Export to spreadsheet", Diagnostics = new Dictionary<string, string> { ["appCpu"] = "97%" } }).Cause);
    }

    [Fact]
    public void Lost_driver_session_is_not_a_locator_problem()
    {
        var d = Run(new Case { Error = "WebDriverException: A session is either terminated or not started", Detail = null, Tree = null, Screenshot = false });
        Assert.Equal("driver-lost", d.Cause);
        // No capture where earlier steps had one, on a failed lookup: the session was gone.
        var silent = Run(new Case { Target = "By.Name: Export", Tree = null, Screenshot = false });
        Assert.Equal("driver-lost", silent.Cause);
        Assert.Contains(silent.Evidence, e => e.Contains("no screenshot or UI tree"));
    }

    [Fact]
    public void Locked_desktop_is_the_environment()
    {
        var d = Run(new Case { Target = "By.AccessibilityId: btnSav", Environment = new Dictionary<string, string> { ["desktop"] = "Winlogon" } });
        Assert.Equal("environment", d.Cause);
    }

    [Fact]
    public void Stale_and_generic_errors()
    {
        Assert.Equal("stale-element", Run(new Case { Error = "StaleElementReferenceException: stale element reference", Detail = null }).Cause);
        var d = Run(new Case { Error = "InvalidOperationException: Order total was 0", Detail = "System.InvalidOperationException: Order total was 0\n   at X", Target = null });
        Assert.Equal("step-error", d.Cause);
        Assert.Contains("OrderPage.cs:45", d.Fix);
        Assert.Equal("InvalidOperationException", d.ErrorType);
    }

    [Fact]
    public void Failure_outside_steps_is_an_assertion()
    {
        var d = Run(new Case { FailInStep = false, FailureMessage = "Assert.AreEqual failed. Expected:<3>. Actual:<2>." });
        Assert.Equal("assertion", d.Cause);
        Assert.Contains("Expected:<3>", d.Summary);
    }

    [Fact]
    public void Passed_and_aborted()
    {
        var passed = Run(new Case { Outcome = "passed", FailInStep = false });
        Assert.Equal("passed", passed.Cause);
        Assert.Equal("", passed.Ui);
        var aborted = Run(new Case { Outcome = "aborted", FailInStep = false });
        Assert.Equal("aborted", aborted.Cause);
    }

    [Fact]
    public void Browser_errors_just_before_a_web_failure_are_evidence()
    {
        var c = new Case { Origin = "web", Target = "GetByTestId(\"save\")", Error = "TimeoutException: Timeout 30000ms exceeded.", Detail = null, Tree = null };
        c.Extra.Add(new TraceEvent { Seq = 9, Kind = "log", Origin = "web", Name = "HTTP 500 POST https://app.example/api/orders", Start = T0.AddSeconds(4) });
        var d = Run(c);
        Assert.Equal("web-step", d.Cause);
        Assert.Contains(d.Evidence, e => e.Contains("HTTP 500 POST"));
    }

    [Fact]
    public void Text_answer_stays_small()
    {
        var d = Run(new Case { Target = "By.AccessibilityId: btnSav" });
        var text = d.ToText();
        Assert.Contains("Cause:    locator-typo (high)", text);
        Assert.Contains("UI at the failure (256 elements", text);
        // The whole UI tree of this window is ~16,000 characters as compact text and ~130,000 as XML.
        Assert.True(text.Length < 1500, $"diagnosis is {text.Length} characters");
    }

    [Fact]
    public void Focused_tree_keeps_the_focus_within_the_budget()
    {
        var tree = TraceAnalysis.ParseTree(UiTreeFixture.Build(new UiTreeFixture.Options { GridRows = 200 }));
        var cell = tree.Last(e => e.Name == "Widget 150");
        var marks = new Dictionary<UiElement, string> { [cell] = "<- here" };
        var big = TraceAnalysis.FocusedTree(tree, marks, 4000);
        Assert.Contains("\"Widget 150\"", big);
        Assert.Contains("<- here", big);
        Assert.Contains("... ", big);                 // rows left out
        Assert.Contains("e0 Window", big);            // the root stays for orientation
        var small = TraceAnalysis.FocusedTree(tree, marks, 300);
        Assert.True(small.Length <= 300, $"{small.Length} characters");
        Assert.Contains("<- here", small);
        Assert.True(small.Length < big.Length);
    }

    [Fact]
    public void Focused_tree_without_focus_shows_the_top()
    {
        var tree = TraceAnalysis.ParseTree(UiTreeFixture.Build());
        var text = TraceAnalysis.FocusedTree(tree, new Dictionary<UiElement, string>());
        Assert.StartsWith("e0 Window \"Orders - Contoso\" id=OrdersWindow", text);
        Assert.Contains("e12 ToolBar id=toolbar", text);
    }

    [Fact]
    public void Parse_tree_reads_element_states()
    {
        var tree = TraceAnalysis.ParseTree(UiTreeFixture.Build(new UiTreeFixture.Options { SaveEnabled = false }));
        var save = tree.Single(e => e.AutomationId == "btnSave");
        Assert.False(save.IsEnabled);
        Assert.False(save.IsOffscreen);
        Assert.Equal(15, save.Index);
        Assert.True(tree.Single(e => e.AutomationId == "txtNotes").HasKeyboardFocus);
    }

    [Fact]
    public void Markdown_leads_with_the_diagnosis_and_keeps_the_test_frames()
    {
        var (meta, events, res) = Build(new Case { Target = "By.AccessibilityId: btnSav" });
        var md = TraceReport.Markdown(meta, events, id => res.TryGetValue(id, out var b) ? b : null, "t.zip");
        Assert.True(md.IndexOf("## Diagnosis", StringComparison.Ordinal) < md.IndexOf("## Failure", StringComparison.Ordinal));
        Assert.Contains("**Cause:** `locator-typo`", md);
        Assert.Contains("OrderPage.cs:line 45", md);
        Assert.DoesNotContain("at OpenQA.Selenium.WebDriver.Execute(", md);
        Assert.Contains("frames of System, Microsoft, Selenium/Appium and WinTrace left out", md);
        Assert.Contains("wintrace diagnose \"t.zip\"", md);
    }

    [Fact]
    public void Markdown_of_a_long_failed_test_keeps_the_steps_before_the_failure()
    {
        var rec = new TraceRecorder(null, new TraceOptions { CaptureCallSite = false, CaptureEnvironment = false });
        for (var i = 0; i < 100; i++) rec.Step("click", "By.Name: Row " + i, () => { });
        try { rec.Step("click", "By.Name: Save", () => throw new InvalidOperationException("boom")); } catch (InvalidOperationException) { }
        rec.SetOutcome(true);
        var md = TraceReport.Markdown(rec.GetMetadata(), rec.Events, _ => null);
        var steps = md.Substring(md.IndexOf("## Steps", StringComparison.Ordinal));
        Assert.Contains("| 1 | ok |", steps);
        Assert.Contains("| ... | | | | | | 71 more rows here", steps);
        Assert.Contains("| 77 | ok |", steps);
        Assert.Contains("| 101 | **FAIL** |", steps);
    }
}
