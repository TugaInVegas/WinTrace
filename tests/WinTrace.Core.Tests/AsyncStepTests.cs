using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WinTrace;
using Xunit;

public class AsyncStepTests
{
    [Fact]
    public async Task StepAsync_records_the_awaited_duration()
    {
        var rec = new TraceRecorder();
        await rec.StepAsync("wait", null, () => Task.Delay(120));
        var e = Assert.Single(rec.Events);
        Assert.Equal("wait", e.Name);
        Assert.True(e.DurationMs >= 100, $"duration was {e.DurationMs} ms");
        Assert.Null(e.Error);
    }

    [Fact]
    public async Task StepAsync_records_the_error_and_rethrows()
    {
        var rec = new TraceRecorder();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rec.StepAsync("save", "Save", async () => { await Task.Yield(); throw new InvalidOperationException("disk full"); }));
        Assert.Equal("disk full", ex.Message);
        Assert.Contains("disk full", rec.Events.Single().Error);
        Assert.True(rec.HasErrors);
    }

    [Fact]
    public async Task StepAsync_returns_the_value()
    {
        var rec = new TraceRecorder();
        var n = await rec.StepAsync("count", null, async () => { await Task.Yield(); return 42; });
        Assert.Equal(42, n);
    }

    [Fact]
    public void Sync_step_that_returns_a_task_logs_a_hint()
    {
        var rec = new TraceRecorder();
        rec.Step("fire and forget", null, () => Task.Delay(1));
        Assert.Contains(rec.Events, e => e.Kind == "log" && e.Name.Contains("use StepAsync"));
    }

    [Fact]
    public async Task Current_flows_per_async_context()
    {
        var a = new TraceRecorder();
        var b = new TraceRecorder();
        async Task<TraceRecorder?> Run(TraceRecorder r)
        {
            TraceRecorder.Current = r;
            await Task.Delay(30);
            return TraceRecorder.Current;
        }
        var results = await Task.WhenAll(Task.Run(() => Run(a)), Task.Run(() => Run(b)));
        Assert.Same(a, results[0]);
        Assert.Same(b, results[1]);
    }

    [Fact]
    public void Two_sessions_with_the_same_name_get_different_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        var s1 = new TraceSession("Same_Test", null, dir) { WriteHtml = false };
        var s2 = new TraceSession("Same_Test", null, dir) { WriteHtml = false };
        s1.Recorder.Step("x", null, () => { });
        s2.Recorder.Step("x", null, () => { });
        var f1 = s1.Finish(testFailed: true);
        var f2 = s2.Finish(testFailed: true);
        Assert.NotEqual(f1[0], f2[0]);
        Assert.True(File.Exists(f1[0]) && File.Exists(f2[0]));
    }
}
