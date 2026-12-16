using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using WinTrace;
using Xunit;

public class ChildTraceTests
{
    sealed class Source : ITraceSource
    {
        readonly byte _id;
        int _n;
        public Source(byte id) { _id = id; }
        public byte[]? CaptureScreenshot() => new byte[] { 0x89, _id, (byte)++_n };
        public string? CaptureSnapshot() => "<Window Name=\"w" + _id + "\"/>";
    }

    static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-child-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // What another project's library does: its own session, steps and outcome.
    static void BillingSteps(string dir, bool fail = false)
    {
        var child = new TraceSession("Create invoice", new Source(2), dir, new TraceOptions { Component = "Billing" });
        var failed = false;
        try
        {
            child.Recorder.Step("open invoices", null, () => { });
            child.Recorder.Step("click", "btnSave", () => { if (fail) throw new InvalidOperationException("no such element: btnSave"); });
        }
        catch { failed = true; throw; }
        finally { child.Finish(failed); }
    }

    [Fact]
    public void Nested_steps_and_logs_know_their_parent_step()
    {
        var rec = new TraceRecorder(new Source(1));
        rec.Step("outer", null, () =>
        {
            rec.Step("inner", null, () => rec.Log("hello"));
        });
        rec.Step("next", null, () => { });
        var ev = rec.Events;
        Assert.Null(ev.Single(e => e.Name == "outer").ParentSeq);
        Assert.Equal(ev.Single(e => e.Name == "outer").Seq, ev.Single(e => e.Name == "inner").ParentSeq);
        Assert.Equal(ev.Single(e => e.Name == "inner").Seq, ev.Single(e => e.Name == "hello").ParentSeq);
        Assert.Null(ev.Single(e => e.Name == "next").ParentSeq);
    }

    [Fact]
    public async Task Async_nested_steps_know_their_parent_step()
    {
        var rec = new TraceRecorder(null);
        await rec.StepAsync("outer", null, async () =>
        {
            await Task.Yield();
            await rec.StepAsync("inner", null, () => Task.Delay(1));
        });
        Assert.Equal(rec.Events.Single(e => e.Name == "outer").Seq, rec.Events.Single(e => e.Name == "inner").ParentSeq);
    }

    [Fact]
    public void Session_started_inside_a_step_records_into_the_parent_trace()
    {
        var dir = NewDir();
        var parent = new TraceSession("Order flow", new Source(1), dir) { SaveOnlyOnFailure = false, WriteHtml = false, WriteMarkdown = false };
        using (parent.Recorder.Group("Checkout"))
            parent.Recorder.Step("run billing", null, () => BillingSteps(dir));
        Assert.Same(parent.Recorder, TraceRecorder.Current);
        parent.Recorder.Step("after", null, () => { });
        var files = parent.Finish(false);

        Assert.Single(files);
        Assert.Single(Directory.GetFiles(dir, "*.zip"));
        var t = TraceReader.Read(files[0], null);
        var run = t.Events.Single(e => e.Name == "run billing");
        var child = t.Events.Where(e => e.Component == "Billing").ToList();
        Assert.Equal(2, child.Count);
        Assert.All(child, e => Assert.Equal(run.Seq, e.ParentSeq));
        Assert.All(child, e => Assert.Equal("Checkout", e.Group));
        Assert.All(child, e => Assert.NotNull(t.Resource(e.ScreenshotAfter!)));
        Assert.True(child.All(e => e.Seq > run.Seq) && child.All(e => e.Seq < t.Events.Single(x => x.Name == "after").Seq));
        Assert.Equal(t.Events.Count, t.Events.Select(e => e.Seq).Distinct().Count());
        var r = Assert.Single(t.Meta.Children);
        Assert.Equal("Billing", r.Component);
        Assert.Equal("Create invoice", r.Title);
        Assert.Equal("passed", r.Outcome);
        Assert.Equal(run.Seq, r.ParentSeq);
        Assert.Equal(2, r.Steps);
        Assert.Equal(t.Meta.TraceId, t.Events.Count > 0 ? t.Meta.TraceId : null);
    }

    [Fact]
    public void A_failure_in_the_child_is_the_failure_of_the_parent()
    {
        var dir = NewDir();
        var parent = new TraceSession("Order flow", new Source(1), dir) { WriteHtml = false };
        Assert.Throws<InvalidOperationException>(() => parent.Recorder.Step("run billing", null, () => BillingSteps(dir, fail: true)));
        var files = parent.Finish(true, null, "no such element: btnSave");

        var t = TraceReader.Read(files.Single(f => f.EndsWith(".zip")), null);
        var click = t.Events.Single(e => e.Name == "click");
        var run = t.Events.Single(e => e.Name == "run billing");
        Assert.Equal(click.Seq, run.CauseSeq);
        Assert.Equal("failed", t.Meta.Children[0].Outcome);
        var step = TraceAnalysis.FailureStep(t.Meta, t.Events, out _);
        Assert.Same(click, step);
        var d = TraceAnalysis.Diagnose(t.Meta, t.Events, t.Resource);
        Assert.Equal("Billing", d.Component);
        Assert.Contains("[Billing] click", d.ToText());
        Assert.Contains(d.Evidence, x => x.Contains("child trace of Billing"));
        var md = File.ReadAllText(files.Single(f => f.EndsWith(".md")));
        Assert.Contains("Child trace: **Billing**", md);
        Assert.Contains("[Billing] click", md);
    }

    [Fact]
    public void Sessions_started_outside_steps_stay_separate()
    {
        var dir = NewDir();
        var a = new TraceSession("A", null, dir) { WriteHtml = false };
        var b = new TraceSession("B", null, dir) { WriteHtml = false };
        Assert.False(b.IsChild);
        b.Finish(false);
        a.Finish(false);
        var off = new TraceSession("C", null, dir) { WriteHtml = false };
        off.Recorder.Step("s", null, () =>
        {
            var d = new TraceSession("D", null, dir, new TraceOptions { JoinParentTrace = false });
            Assert.False(d.IsChild);
            d.Finish(false);
        });
        off.Finish(false);
    }

    [Fact]
    public void Component_scope_tags_steps()
    {
        var rec = new TraceRecorder(null);
        using (rec.Component("Billing")) rec.Step("a", null, () => { });
        rec.Step("b", null, () => { });
        Assert.Equal("Billing", rec.Events[0].Component);
        Assert.Null(rec.Events[1].Component);
        Assert.Equal("[Billing] ", TraceAnalysis.Tag(rec.Events[0]));
    }

    [Fact]
    public void Child_process_saves_its_trace_and_the_parent_imports_it_under_the_step()
    {
        var dir = NewDir();
        var childDir = Path.Combine(dir, "children");
        var parent = new TraceSession("Order flow", new Source(1), dir) { SaveOnlyOnFailure = false, WriteHtml = false, WriteMarkdown = false };
        IDictionary<string, string> env = null!;
        parent.Recorder.Step("run billing process", null, () =>
        {
            env = parent.Recorder.ChildProcessEnvironment(childDir);
            // The child process: its sessions see the variables.
            foreach (var kv in env) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            try
            {
                // (In this test it runs inside the parent's step in the same process, so it must not join it in process.)
                var child = new TraceSession("Create invoice", new Source(2), "ignored", new TraceOptions { Component = "Billing", JoinParentTrace = false });
                Assert.False(child.IsChild);
                Assert.Equal(childDir, child.OutputDir);
                child.Recorder.Step("click", "btnSave", () => { });
                var saved = Assert.Single(child.Finish(false));
                Assert.Equal(parent.Recorder.TraceId, TraceReader.ReadSummary(saved).Meta.ParentTraceId);
                Assert.NotNull(TraceReader.ReadSummary(saved).Meta.ParentStepSeq);
            }
            finally { foreach (var kv in env) Environment.SetEnvironmentVariable(kv.Key, null); }
            Assert.Equal(1, parent.Recorder.ImportChildTraces(childDir));
            Assert.Equal(0, parent.Recorder.ImportChildTraces(childDir));
        });
        Assert.Equal(parent.Recorder.TraceId, env[ChildTraces.ParentTraceVariable]);
        var t = TraceReader.Read(parent.Finish(false)[0], null);
        var run = t.Events.Single(e => e.Name == "run billing process");
        var click = t.Events.Single(e => e.Name == "click");
        Assert.Equal("Billing", click.Component);
        Assert.Equal(run.Seq, click.ParentSeq);
        Assert.NotNull(t.Resource(click.ScreenshotAfter!));
        Assert.Equal("Create invoice_", t.Meta.Children[0].File!.Substring(0, 15));
    }

    [Fact]
    public void Imported_after_the_steps_a_child_goes_under_the_step_that_was_running_in_time_order()
    {
        var dir = NewDir();
        var parentRec = new TraceRecorder(new Source(1));
        var childRec = new TraceRecorder(new Source(2), new TraceOptions { Title = "Other suite" });
        parentRec.Step("first", null, () => { });
        parentRec.Step("wait for other suite", null, () =>
        {
            System.Threading.Thread.Sleep(5);
            childRec.Step("child step", null, () => { });
            System.Threading.Thread.Sleep(5);
        });
        parentRec.Step("last", null, () => { });
        var childZip = childRec.Save(Path.Combine(dir, "child.zip"));

        var r = parentRec.ImportChildTrace(childZip, "Suite");
        Assert.NotNull(r);
        var names = parentRec.Events.Select(e => e.Name).ToList();
        Assert.Equal(new[] { "first", "wait for other suite", "child step", "last" }, names);
        Assert.Equal(new[] { 1, 2, 3, 4 }, parentRec.Events.Select(e => e.Seq));
        Assert.Equal(2, parentRec.Events[2].ParentSeq);
        Assert.Equal("Suite", parentRec.Events[2].Component);
        Assert.Equal(3, r!.FirstSeq);

        Assert.Null(parentRec.ImportChildTrace(Path.Combine(dir, "missing.zip")));
        Assert.Contains(parentRec.Events, e => e.Kind == "log" && e.Name.StartsWith("Child trace not imported"));
    }

    [Fact]
    public void Merge_joins_saved_traces_and_renames_clashing_playwright_traces()
    {
        var dir = NewDir();
        var a = new TraceRecorder(new Source(1));
        a.Step("parent step", null, () => { });
        var b = new TraceRecorder(new Source(2), new TraceOptions { Component = "Billing" });
        b.Step("child step", null, () => { });
        var pa = TraceReader.Read(a.Save(Path.Combine(dir, "a.zip")), null);
        var pb = TraceReader.Read(b.Save(Path.Combine(dir, "b.zip")), null);
        pa.Resources["playwright/web.zip"] = new byte[] { 1 };
        pa.Meta.PlaywrightTraces.Add(new PlaywrightTraceRef { File = "playwright/web.zip" });
        pb.Resources["playwright/web.zip"] = new byte[] { 2 };
        pb.Meta.PlaywrightTraces.Add(new PlaywrightTraceRef { File = "playwright/web.zip" });
        pb.Events[0].ScreenshotAfter = "playwright/web.zip!resources/page@1.jpeg";

        var r = ChildTraces.Merge(pa, pb);
        Assert.Equal("Billing", r.Component);
        Assert.Equal(new[] { "playwright/web.zip", "playwright/web-2.zip" }, pa.Meta.PlaywrightTraces.Select(p => p.File));
        Assert.Equal(new byte[] { 2 }, pa.Resources["playwright/web-2.zip"]);
        Assert.Equal("playwright/web-2.zip!resources/page@1.jpeg", pa.Events.Single(e => e.Name == "child step").ScreenshotAfter);
    }

    // A Playwright trace as another runner saves it: one action per call, the title given to Tracing.StartAsync.
    static void PlaywrightTrace(string path, DateTimeOffset start, string? title, params (string Method, double At, string? Error)[] calls)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder();
        sb.Append("{\"type\":\"context-options\",\"version\":6,\"wallTime\":").Append(start.ToUnixTimeMilliseconds()).Append(",\"monotonicTime\":0");
        if (title != null) sb.Append(",\"title\":\"").Append(title).Append('"');
        sb.Append("}\n");
        var i = 1;
        foreach (var (method, at, error) in calls)
        {
            var id = "call@" + i++;
            sb.Append($"{{\"type\":\"before\",\"callId\":\"{id}\",\"startTime\":{at},\"class\":\"Frame\",\"method\":\"{method}\",\"params\":{{\"selector\":\"#ok\"}}}}\n");
            sb.Append($"{{\"type\":\"after\",\"callId\":\"{id}\",\"endTime\":{at + 1}{(error != null ? $",\"error\":{{\"message\":\"{error}\",\"name\":\"TimeoutError\"}}" : "")}}}\n");
        }
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var w = new StreamWriter(zip.CreateEntry("trace.trace").Open());
        w.Write(sb.ToString());
    }

    [Fact]
    public void A_folder_of_per_step_Playwright_traces_joins_as_one_child_with_a_step_each()
    {
        var dir = NewDir();
        var run = Path.Combine(dir, "run-42");
        var rec = new TraceRecorder(new Source(1));
        rec.Step("sign in", null, () => { });
        Assert.Throws<InvalidOperationException>(() => rec.Step("checkout scenario", null, () =>
        {
            var t0 = DateTimeOffset.UtcNow;
            PlaywrightTrace(Path.Combine(run, "01-login", "trace.zip"), t0, null, ("goto", 0, null), ("fill", 0.2, null));
            PlaywrightTrace(Path.Combine(run, "02-pay", "trace.zip"), t0.AddMilliseconds(1), null, ("click", 0, "Timeout 5000ms exceeded"));
            File.WriteAllText(Path.Combine(run, "scenario.log"), "{}");
            System.Threading.Thread.Sleep(5); // the scenario outlasts its child steps
            throw new InvalidOperationException("scenario failed at step pay");
        }));
        rec.Step("sign out", null, () => { });

        Assert.Equal(1, rec.ImportChildTraces(run, "Shop"));
        Assert.Equal(0, rec.ImportChildTraces(run, "Shop"));

        var events = rec.Events;
        var scenario = events.Single(e => e.Name == "checkout scenario");
        var login = events.Single(e => e.Name == "01-login");
        var pay = events.Single(e => e.Name == "02-pay");
        Assert.Equal(scenario.Seq, login.ParentSeq);
        Assert.Equal(scenario.Seq, pay.ParentSeq);
        Assert.Equal("Shop", pay.Component);
        Assert.Equal("error", pay.Kind);
        Assert.Contains("Timeout 5000ms", pay.Error);
        Assert.Equal("action", login.Kind);
        var click = events.Single(e => e.Name.Contains("click") && e.Origin == "web");
        Assert.Equal(pay.Seq, click.ParentSeq);
        Assert.Equal(pay.CauseSeq, click.Seq);
        Assert.All(events.Where(e => e.Origin == "web" && e != login && e != pay && e.Component == "Shop"), e => Assert.NotNull(e.ParentSeq));
        // Seqs stay in time order: the scenario, its child steps, then the next step.
        var order = events.Select(e => e.Name).ToList();
        Assert.True(order.IndexOf("checkout scenario") < order.IndexOf("01-login"));
        Assert.True(order.IndexOf("02-pay") < order.IndexOf("sign out"));

        var child = Assert.Single(rec.GetMetadata().Children);
        Assert.Equal("Shop", child.Component);
        Assert.Equal("run-42", child.Title);
        Assert.Equal("failed", child.Outcome);
        Assert.Equal(scenario.Seq, child.ParentSeq);
        Assert.Equal(2, rec.GetMetadata().PlaywrightTraces.Count);

        var path = rec.Save(Path.Combine(dir, "parent.zip"));
        var loaded = TraceReader.Read(path, null);
        Assert.Equal(2, loaded.Meta.PlaywrightTraces.Count);
        Assert.All(loaded.Meta.PlaywrightTraces, p => Assert.True(loaded.Resources.ContainsKey(p.File)));
        var text = TraceAnalysis.Diagnose(loaded.Meta, loaded.Events, loaded.Resource).ToText();
        Assert.True(text.Contains("[Shop") && text.Contains("click"), text);
        Assert.Contains("playwright/02-pay.zip", text);
    }

    [Fact]
    public void A_step_started_by_a_callback_holds_a_Playwright_trace_named_by_its_title()
    {
        var dir = NewDir();
        var rec = new TraceRecorder(new Source(1));
        Assert.Null(rec.CurrentStepSeq);
        var scenario = rec.StartStep("Checkout: pay invoice", "scenario");
        Assert.Equal(scenario.Seq, rec.CurrentStepSeq);
        rec.Step("prepare", null, () => { });
        var zip = Path.Combine(dir, "step.zip");
        PlaywrightTrace(zip, DateTimeOffset.UtcNow, "pay (run 7)", ("click", 0, null));
        var reference = rec.ImportChildTrace(zip, "Shop");
        scenario.Fail("amount did not match");
        scenario.Dispose();
        Assert.Null(rec.CurrentStepSeq);

        Assert.NotNull(reference);
        var events = rec.Events;
        var step = events.Single(e => e.Name == "Checkout: pay invoice");
        Assert.Equal("error", step.Kind);
        Assert.Contains("amount did not match", step.Error);
        Assert.Equal(step.Seq, events.Single(e => e.Name == "prepare").ParentSeq);
        var wrapper = events.Single(e => e.Name == "pay (run 7)");
        Assert.Equal(step.Seq, wrapper.ParentSeq);
        Assert.Equal("pay (run 7)", rec.GetMetadata().PlaywrightTraces.Single().Title);
        Assert.Equal(1, events.Count(e => e.Name == "Checkout: pay invoice"));
    }

    [Fact]
    public void Files_that_are_not_traces_are_left_alone()
    {
        var dir = NewDir();
        File.WriteAllText(Path.Combine(dir, "notes.zip"), "not a zip");
        using (var z = ZipFile.Open(Path.Combine(dir, "other.zip"), ZipArchiveMode.Create)) z.CreateEntry("readme.txt");
        var rec = new TraceRecorder();
        Assert.Equal(0, rec.ImportChildTraces(dir));
        Assert.Empty(rec.GetMetadata().Children);
    }

    [Fact]
    public void A_short_child_at_the_end_of_a_step_joins_that_step_though_its_recorded_end_is_earlier()
    {
        var t0 = DateTimeOffset.UtcNow;
        var parent = new LoadedTrace { Meta = new TraceMetadata { Title = "parent", Started = t0 } };
        parent.Events.Add(new TraceEvent { Seq = 1, Name = "before", Start = t0, DurationMs = 10 });
        // Its body ran until about +40 ms, but the duration leaves out the capture at its start.
        parent.Events.Add(new TraceEvent { Seq = 2, Name = "run billing", Start = t0.AddMilliseconds(20), DurationMs = 15, CaptureMs = 3 });
        parent.Events.Add(new TraceEvent { Seq = 3, Name = "after", Start = t0.AddMilliseconds(80), DurationMs = 10 });
        var child = new LoadedTrace { Meta = new TraceMetadata { Title = "Create invoice", Component = "Billing", Started = t0 } };
        child.Events.Add(new TraceEvent { Seq = 1, Name = "click", Start = t0.AddMilliseconds(40), DurationMs = 0.02, Kind = "error" });

        var reference = ChildTraces.Merge(parent, child);

        Assert.Equal(parent.Events.Single(e => e.Name == "run billing").Seq, reference.ParentSeq);
        Assert.Equal(reference.ParentSeq, parent.Events.Single(e => e.Name == "click").ParentSeq);
    }
}
