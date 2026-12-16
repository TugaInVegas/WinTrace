using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinTrace;
using Xunit;

public class JsonOutputTests
{
    static (int Exit, string Out) RunCli(params string[] args)
    {
        var dll = Path.Combine(Path.GetDirectoryName(typeof(WinTrace.Cli.TraceFiles).Assembly.Location)!, "WinTrace.Cli.dll");
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout);
    }

    [Fact]
    public void Summary_and_inspect_json_carry_the_schema_version()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        var s = new TraceSession("Json_Test", null, dir) { WriteHtml = false };
        try { s.Recorder.Step("click", "By.Name: Save", () => throw new InvalidOperationException("not found")); } catch (InvalidOperationException) { }
        var zip = s.Finish(testFailed: true).Single(f => f.EndsWith(".zip"));

        foreach (var command in new[] { "summary", "inspect", "diagnose" })
        {
            var (exit, output) = RunCli(command, zip, "--json");
            Assert.True(exit is 0 or 1, $"{command} exited with {exit}");
            using var doc = JsonDocument.Parse(output);
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }
    }

    [Fact]
    public void Diagnose_gives_the_cause_and_fix_in_a_few_hundred_tokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        var s = new TraceSession("Diagnose_Test", new TreeSource(), dir) { WriteHtml = false };
        try { s.Recorder.Step("click", "By.AccessibilityId: btnSav", () => throw new InvalidOperationException("An element could not be located on the page using the given search parameters.")); }
        catch (InvalidOperationException) { }
        var zip = s.Finish(testFailed: true).Single(f => f.EndsWith(".zip"));

        var (exit, text) = RunCli("diagnose", zip);
        Assert.Equal(1, exit);
        Assert.Contains("Cause:    locator-typo (high)", text);
        Assert.Contains("Replace \"btnSav\" with \"btnSave\"", text);
        Assert.Contains("--verify \"accessibilityid=btnSave\"", text);
        Assert.True(text.Length < 2000, $"diagnose printed {text.Length} characters");

        var (_, json) = RunCli("diagnose", zip, "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("locator-typo", doc.RootElement.GetProperty("cause").GetString());
        Assert.Equal("btnSave", doc.RootElement.GetProperty("locatorFix").GetProperty("newValue").GetString());
        Assert.False(doc.RootElement.TryGetProperty("ui", out var ui) && ui.ValueKind == JsonValueKind.Null, "nulls are left out");
    }

    sealed class TreeSource : ITraceSource
    {
        public byte[]? CaptureScreenshot() => new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 };
        public string? CaptureSnapshot() =>
            "<Window Name=\"Orders\" AutomationId=\"main\"><ToolBar AutomationId=\"toolbar\"><Button Name=\"New\" AutomationId=\"btnNew\"/>" +
            "<Button Name=\"Save\" AutomationId=\"btnSave\" IsEnabled=\"True\"/></ToolBar></Window>";
    }

    [Fact]
    public void Inspect_sizes_and_html_input()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        var s = new TraceSession("Sizes_Test", null, dir);
        try { s.Recorder.Step("click", "By.Name: Save", () => throw new InvalidOperationException("not found")); } catch (InvalidOperationException) { }
        var files = s.Finish(testFailed: true);
        var zip = files.Single(f => f.EndsWith(".zip"));
        var html = files.Single(f => f.EndsWith(".html"));

        var (exit, json) = RunCli("inspect", zip, "--sizes", "--json");
        Assert.Equal(0, exit);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("bytes").GetInt64() > 0);
            Assert.Contains(doc.RootElement.GetProperty("parts").EnumerateArray(), p => p.GetProperty("name").GetString() == "Events and metadata");
        }

        // The HTML stands in for the zip.
        var (hexit, text) = RunCli("diagnose", html);
        Assert.Equal(1, hexit);
        Assert.Contains("not found", text);
    }

    [Fact]
    public void Merge_as_children_joins_another_projects_trace_under_the_running_step()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var parent = new TraceRecorder(null, new WinTrace.TraceOptions { Title = "Order flow" });
        var child = new TraceRecorder(null, new WinTrace.TraceOptions { Title = "Create invoice", Component = "Billing" });
        try
        {
            parent.Step("run billing", null, () =>
            {
                System.Threading.Thread.Sleep(5);
                child.Step("click", "By.Name: Save", () => throw new InvalidOperationException("not found"));
            });
        }
        catch (InvalidOperationException) { }
        parent.SetOutcome(true);
        child.SetOutcome(true);
        var p = parent.Save(Path.Combine(dir, "parent.zip"));
        var c = child.Save(Path.Combine(dir, "child.zip"));
        var output = Path.Combine(dir, "joined.zip");

        var (exit, text) = RunCli("merge", p, c, "--as-children", "--out", output);
        Assert.Equal(0, exit);
        Assert.Contains(output, text);
        var t = TraceReader.Read(output, null);
        var click = t.Events.Single(e => e.Name == "click");
        Assert.Equal("Billing", click.Component);
        Assert.Equal(t.Events.Single(e => e.Name == "run billing").Seq, click.ParentSeq);
        Assert.Single(t.Meta.Children);

        var (_, diag) = RunCli("diagnose", output);
        Assert.Contains("[Billing] click", diag);
        var (_, json) = RunCli("summary", output, "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Billing", doc.RootElement.GetProperty("children")[0].GetProperty("component").GetString());
    }

    [Fact]
    public void Merge_takes_the_value_of_screencast_as_an_option_not_a_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wintrace-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var pw = Path.Combine(dir, "web.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(pw, System.IO.Compression.ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("trace.trace").Open()))
            w.Write($"{{\"type\":\"context-options\",\"wallTime\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"monotonicTime\":0}}\n" +
                    "{\"type\":\"before\",\"callId\":\"call@1\",\"startTime\":0,\"class\":\"Frame\",\"method\":\"goto\",\"params\":{\"url\":\"http://x\"}}\n" +
                    "{\"type\":\"after\",\"callId\":\"call@1\",\"endTime\":10}\n");
        var output = Path.Combine(dir, "out.zip");

        var (exit, text) = RunCli("merge", pw, "--screencast", "all", "--out", output);
        Assert.True(exit == 0, text);
        Assert.True(File.Exists(output), text);
        Assert.DoesNotContain("all", TraceReader.Read(output, null).Meta.PlaywrightTraces.Select(p => p.File));
    }
}
