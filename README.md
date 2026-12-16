# WinTrace

[![NuGet](https://img.shields.io/nuget/v/WinTrace.Core.svg)](https://www.nuget.org/packages/WinTrace.Core)
[![CI](https://github.com/TugaInVegas/WinTrace/actions/workflows/ci.yml/badge.svg)](https://github.com/TugaInVegas/WinTrace/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](https://github.com/TugaInVegas/WinTrace/blob/main/LICENSE)

**Playwright-style traces for Windows desktop UI tests.** When a test fails, open one HTML file and see
every step: screenshots before and after, timings, the error and stack trace, the UI Automation tree at the
moment of failure, and an optional screen recording synced to the steps.

Works with **WinAppDriver** and **NovaWindowsDriver** (any Appium/Selenium Windows driver), and with any test
framework: MSTest, NUnit, xUnit.

![WinTrace viewer: step list, timeline, failure banner, before/after screenshots and video](https://raw.githubusercontent.com/TugaInVegas/WinTrace/main/docs/images/viewer-overview.png)

## Why

Desktop UI tests fail with messages like *"An element could not be located"*. Finding out why means re-running
the test and watching it. WinTrace records what happened, so the trace shows which step failed, what the screen
looked like and what the UI tree actually contained. A typo in a locator stands out at once:

![UI tree picker: hover the screenshot to highlight elements and copy their locator](https://raw.githubusercontent.com/TugaInVegas/WinTrace/main/docs/images/viewer-picker.png)

## Install

```
dotnet add package WinTrace.Appium        # adapter for WinAppDriver / NovaWindowsDriver (brings WinTrace.Core)
dotnet tool install -g WinTrace.Cli       # optional: the wintrace command (diagnose, inspect, report, snapshot...)
```

## Five-minute setup (MSTest)

```csharp
using WinTrace;
using WinTrace.Appium;

[TestClass]
public class CustomerFormTests
{
    public TestContext TestContext { get; set; } = null!;
    TraceSession _trace = null!;

    [TestInitialize]
    public void Init() =>
        _trace = new TraceSession(TestContext.TestName!, new AppiumTraceSource(() => Driver));

    [TestMethod]
    public void SubmitCustomer()
    {
        var rec = _trace.Recorder;
        using (rec.Group("Fill in form"))
        {
            rec.SendKeys(rec.Find(Driver, By.Name("Customer name")), "Ada Lovelace");
            rec.Click(rec.Find(Driver, MobileBy.AccessibilityId("btnSave")));
        }
        rec.Step("submit form", "toolbar/Submit", () => page.Submit());   // any code can be a step
    }

    // Saved only when the test fails, and attached to the .trx so CI publishes it with the results.
    [TestCleanup]
    public void Done() =>
        _trace.Finish(TestContext.CurrentTestOutcome != UnitTestOutcome.Passed, TestContext.AddResultFile);
}
```

A failing run writes `TestResults/WinTrace/<test>_<time>_failed.zip` and, next to it, a `.html`, a `.md` report and
the screenshot at the failure.

**Reading a failure.** Open the `.html` in any browser. A bar at the top says why the test failed and what to change
(for example *locator-typo (high) … Fix: Replace "btnSav" with "btnSave" in OrderPage.cs:45*); click it to go to the step, with its
screenshots, error and UI tree. From a terminal, `wintrace diagnose TestResults` prints the same.

## After the run

`wintrace report <folder> --history <archive> --trx <TestResults>` summarizes a whole run: failures grouped by cause,
each marked **new**, **recurring** or **intermittent** against earlier runs, TRX totals, environment warnings. Inside
Azure Pipelines it goes straight to the run's Summary tab. See
[Run report](https://github.com/TugaInVegas/WinTrace/blob/main/docs/run-report.md).

## Web + desktop in one trace

Tests that use Playwright for a web app and WinAppDriver for a desktop app can merge the Playwright trace into the
WinTrace one: one timeline with web and desktop steps, browser console errors and failed requests, and the original
Playwright trace kept whole to open in Playwright's viewer (DOM snapshots, network, console).
`_trace.Recorder.ImportPlaywrightTrace(path)` in the test, or `wintrace merge` afterwards.
See [Combining with Playwright](https://github.com/TugaInVegas/WinTrace/blob/main/docs/playwright.md).

## Tests that call other projects

When a test calls another project's code (a shared library of steps, a package that runs a web scenario, a helper
process), its trace can join yours under the step that ran it: one timeline, nested steps with a badge per project,
and a diagnosis that points at the step that really failed. A WinTrace session started inside a step joins on its
own; another process or saved files (WinTrace zips, per-step Playwright `trace.zip` files) join with
`ImportChildTraces(folder)` or `wintrace merge --as-children`. See
[Traces across projects](https://github.com/TugaInVegas/WinTrace/blob/main/docs/child-traces.md).

## Using an AI coding agent?

WinTrace is built to be added and used by coding agents (Claude Code, Copilot, Cursor, Codex...). Ask yours:

> Add WinTrace to this test project. Follow https://raw.githubusercontent.com/TugaInVegas/WinTrace/main/docs/ai-agents.md

Then the commands an agent needs most:

```
wintrace diagnose TestResults                          # why the newest failure happened and what to change
wintrace report TestResults                            # a whole run, failures grouped by cause
wintrace snapshot --window "<title>" --find <text>     # real locators from the running app, for new tests
```

What agents get:

- **A Markdown report and the failure screenshot** next to every failed trace: read them, no tool needed.
- **`wintrace diagnose TestResults`**: why the newest failure happened and what to change, in a few hundred tokens:
  a cause code (locator typo, timing, disabled element, another window, app busy, lost driver...), the fix (for a
  mistyped locator, the value to replace and the file and line) and only the part of the UI tree that matters.
- **`wintrace list TestResults --failed`** and **`wintrace inspect TestResults`**: failed tests after a run and the
  newest failure in detail (similar elements with suggested locators, stack trace, `--tree`, `--extract`, `--json`,
  `--sizes` for where a trace's bytes go). Every command reads the `.html` report too, when the zip was not kept.
- **`wintrace snapshot --window "<title>" --find <text>`**: the live UI tree of the running app with a locator per
  element, to write new tests with real locators instead of guesses; `--verify accessibilityid=<id>` measures a
  locator (how many matches, native vs XPath lookup time).
- **`wintrace tail`** for a live view of a running test, and **`wintrace recover`** for a trace of a test that
  crashed or was stopped.
- Per-step **diagnostics** (app not responding, app CPU, screen unchanged) and the app's popups in the UI tree,
  to tell a wrong locator from a busy app.
- **Claude Code skills** ([integrations](https://github.com/TugaInVegas/WinTrace/tree/main/integrations)) for
  debugging a failed UI test and writing a new one, and an
  [`llms.txt`](https://github.com/TugaInVegas/WinTrace/blob/main/llms.txt) (also inside each package).

## Documentation

| Guide | What it covers |
|---|---|
| [AI agents](https://github.com/TugaInVegas/WinTrace/blob/main/docs/ai-agents.md) | Recipe for coding agents to integrate WinTrace, and to debug failures from traces |
| [Getting started](https://github.com/TugaInVegas/WinTrace/blob/main/docs/getting-started.md) | MSTest, NUnit and xUnit setup; page objects; publishing traces from Azure DevOps and GitHub Actions |
| [Using the viewer](https://github.com/TugaInVegas/WinTrace/blob/main/docs/viewer.md) | Timeline, tabs, UI tree picker, keyboard shortcuts, sharing links |
| [Configuration](https://github.com/TugaInVegas/WinTrace/blob/main/docs/configuration.md) | `TraceOptions`, `TraceSession`, trace size, video, privacy and performance tuning |
| [Run report](https://github.com/TugaInVegas/WinTrace/blob/main/docs/run-report.md) | Summarize a run: failures by cause, new / recurring / intermittent, comparison with the last passing run, Azure DevOps summary |
| [Combining with Playwright](https://github.com/TugaInVegas/WinTrace/blob/main/docs/playwright.md) | Merge Playwright traces into WinTrace traces, keep the originals for Playwright's viewer |
| [Traces across projects](https://github.com/TugaInVegas/WinTrace/blob/main/docs/child-traces.md) | Join the traces of code your tests call (other libraries, processes, Playwright runs) under the step that ran it |
| [Writing an adapter](https://github.com/TugaInVegas/WinTrace/blob/main/docs/adapters.md) | Support another tool (e.g. FlaUI) in two methods |
| [API stability](https://github.com/TugaInVegas/WinTrace/blob/main/docs/stability.md) | What will not change before 1.0, and how versions are numbered |
| [Trace format](https://github.com/TugaInVegas/WinTrace/blob/main/docs/trace-format.md) | What is inside `trace.zip`, for tools that read it |
| [Troubleshooting](https://github.com/TugaInVegas/WinTrace/blob/main/docs/troubleshooting.md) | Slow snapshots, missing screenshots, video out of sync, highlight offset |

## Packages

| Package | Purpose |
|---|---|
| [`WinTrace.Core`](https://www.nuget.org/packages/WinTrace.Core) | Recorder, `TraceSession`, trace format, HTML viewer, ffmpeg recorder. netstandard2.0, no UI-automation dependency. |
| [`WinTrace.Appium`](https://www.nuget.org/packages/WinTrace.Appium) | `AppiumTraceSource` and traced `Find`, `FindAll`, `Click`, `SendKeys`, `Clear`. |
| [`WinTrace.Cli`](https://www.nuget.org/packages/WinTrace.Cli) | `wintrace diagnose`, `list`, `summary`, `inspect`, `show`, `report`, `merge`, `tail`, `recover` for traces, and `snapshot` for the live UI tree (console or `--json`, for CI and AI agents). |

## Contributing

Issues and pull requests are welcome; see [CONTRIBUTING.md](https://github.com/TugaInVegas/WinTrace/blob/main/CONTRIBUTING.md) and the
[changelog](https://github.com/TugaInVegas/WinTrace/blob/main/CHANGELOG.md).

License: Apache-2.0
