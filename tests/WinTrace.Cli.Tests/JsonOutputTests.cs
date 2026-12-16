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

        foreach (var command in new[] { "summary", "inspect" })
        {
            var (exit, output) = RunCli(command, zip, "--json");
            Assert.True(exit is 0 or 1, $"{command} exited with {exit}");
            using var doc = JsonDocument.Parse(output);
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        }
    }
}
