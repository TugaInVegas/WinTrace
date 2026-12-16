using System;
using System.IO;
using System.Linq;
using WinTrace;
using Xunit;

public class TraceReportTests
{
    sealed class Source : ITraceSource
    {
        public byte[]? CaptureScreenshot() => new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 };
        public string? CaptureSnapshot() =>
            "<Window Name=\"Sample App\"><Button Name=\"Submit\" AutomationId=\"btnSubmit\"/></Window>";
    }

    static string TempDir() => Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Failed_session_writes_markdown_and_failure_screenshot()
    {
        var s = new TraceSession("SubmitCustomer", new Source(), TempDir());
        using (s.Recorder.Group("Submit"))
            try { s.Recorder.Step("click", "By.AccessibilityId: btnSubmitt", () => throw new InvalidOperationException("not found")); } catch { }
        var files = s.Finish(true, null, "Assert failed");

        var md = files.Single(f => f.EndsWith(".md"));
        var png = files.Single(f => f.EndsWith(".png"));
        Assert.True(File.Exists(png));
        var text = File.ReadAllText(md);
        Assert.Contains("# SubmitCustomer — FAILED", text);
        Assert.Contains("Failure message: `Assert failed`", text);
        Assert.Contains("Step #1 **click** `By.AccessibilityId: btnSubmitt` (group: Submit)", text);
        Assert.Contains("`MobileBy.AccessibilityId(\"btnSubmit\")`", text);
        Assert.Contains("Screenshot at the failure: `" + Path.GetFileName(png) + "`", text);
        Assert.Contains("## Diagnosis", text);
        Assert.Contains("UI at the failure, the part that matters", text);
        Assert.DoesNotContain("UI tree at the failure", text);
        Assert.Contains("wintrace inspect", text);
    }

    [Fact]
    public void Failure_outside_steps_is_explained()
    {
        var rec = new TraceRecorder();
        rec.Step("click", "By.Name: Save", () => { });
        rec.SetOutcome(true, "Expected 2 but was 1");
        var md = TraceReport.Markdown(rec.GetMetadata(), rec.Events, _ => null);
        Assert.Contains("outside the recorded steps", md);
        Assert.Contains("Expected 2 but was 1", md);
    }

    [Fact]
    public void Markdown_can_be_turned_off()
    {
        var s = new TraceSession("t", new Source(), TempDir()) { WriteMarkdown = false, WriteHtml = false };
        s.Recorder.Step("x", null, () => { });
        Assert.Single(s.Finish(true));
    }
}

public class TraceReportHintTests
{
    sealed class Source : ITraceSource
    {
        public byte[]? CaptureScreenshot() => new byte[] { 0x89, 0x50, 0x4E, 0x47, 2 };
        public string? CaptureSnapshot() => "<Window Name=\"Sample App\"><Button Name=\"Save\" AutomationId=\"btnSave\"/></Window>";
    }

    [Fact]
    public void No_similar_element_points_to_the_failure_screenshot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-hint", Guid.NewGuid().ToString("N"));
        var s = new TraceSession("MenuDidNotOpen", new Source(), dir) { WriteHtml = false };
        try { s.Recorder.Step("click", "By.Name: Customer settings", () => throw new InvalidOperationException("not found")); } catch { }
        var files = s.Finish(true);
        var md = File.ReadAllText(files.Single(f => f.EndsWith(".md")));
        var png = Path.GetFileName(files.Single(f => f.EndsWith(".png")));
        Assert.Contains("No UI element resembles `Customer settings`", md);
        Assert.Contains("did not open", md);
        Assert.Contains($"The screenshot at the failure (`{png}`) shows what was on screen.", md);
    }
}

public class TraceReportObservationTests
{
    [Fact]
    public void Failure_section_lists_other_windows_and_observations()
    {
        var rec = new TraceRecorder();
        rec.Step("click", "By.Name: Customers menu", () => { });
        var events = rec.Events.ToList();
        events[0].Diagnostics = new System.Collections.Generic.Dictionary<string, string> { ["screen"] = "unchanged" };
        var failed = new TraceEvent
        {
            Seq = 2, Kind = "error", Name = "find", Target = "By.Name: Customer list", Error = "not found", ErrorDetail = "x",
            Start = DateTimeOffset.UtcNow, Snapshot = "snapshots/s.xml",
            Diagnostics = new System.Collections.Generic.Dictionary<string, string> { ["appResponding"] = "no", ["appCpu"] = "97%" }
        };
        events.Add(failed);
        var meta = rec.GetMetadata();
        meta.Outcome = "failed";
        var tree = "<Window Name=\"Sample App\"><Button Name=\"Save\"/><ProcessWindow Name=\"\" ClassName=\"Popup\" x=\"10\" y=\"20\" width=\"200\" height=\"100\"/></Window>";
        var md = TraceReport.Markdown(meta, events, id => id == "snapshots/s.xml" ? System.Text.Encoding.UTF8.GetBytes(tree) : null);
        Assert.Contains("Other windows of the app that were open", md);
        Assert.Contains("class `Popup` at 10,20, 200x100", md);
        Assert.Contains("**not responding**", md);
        Assert.Contains("app CPU during the step: 97%", md);
        Assert.Contains("the screen did **not change** after the previous step (#1 click", md);
    }

    [Fact]
    public void Runs_of_missed_probes_and_repeated_logs_collapse_to_one_row()
    {
        var rec = new TraceRecorder(null, new TraceOptions { CaptureCallSite = false, CaptureEnvironment = false });
        for (var i = 0; i < 20; i++)
            try { rec.Step("find", "By.Name: Spinner " + (i % 3), Capture.None, () => throw new InvalidOperationException("no such element")); } catch (InvalidOperationException) { }
        for (var i = 0; i < 10; i++) rec.Log("waiting for grid");
        try { rec.Step("click", "By.Name: Save", () => throw new InvalidOperationException("no such element")); } catch (InvalidOperationException) { }
        rec.SetOutcome(true);
        var md = TraceReport.Markdown(rec.GetMetadata(), rec.Events, _ => null);
        var steps = md.Substring(md.IndexOf("## Steps"));
        Assert.Contains("| 1–20 | missed (recovered) |", steps);
        Assert.Contains("20 probes", steps);
        Assert.Contains("| 21–30 | log |", steps);
        Assert.Contains("waiting for grid (x10)", steps);
        Assert.Contains("| 31 | **FAIL** |", steps);
    }

    [Fact]
    public void Long_traces_keep_the_end_where_the_failure_is()
    {
        var rec = new TraceRecorder(null, new TraceOptions { CaptureCallSite = false, CaptureEnvironment = false });
        for (var i = 0; i < 400; i++) rec.Step("click", "By.Name: Row " + i, () => { });
        try { rec.Step("click", "By.Name: Save", () => throw new InvalidOperationException("boom")); } catch (InvalidOperationException) { }
        rec.SetOutcome(true);
        var md = TraceReport.Markdown(rec.GetMetadata(), rec.Events, _ => null);
        Assert.Contains("| 401 | **FAIL** |", md);
        Assert.Contains("more rows here", md);
    }
}
