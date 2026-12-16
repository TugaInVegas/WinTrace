# Integration guide for AI agents

This page is written for AI coding agents (and for people who like checklists).

## Quick start

Install the CLI once: `dotnet tool install -g WinTrace.Cli`. Every command takes a trace (`.zip` or `.html`) or a
folder, and then uses the newest failed trace under it.

| You want to | Run | Then |
|---|---|---|
| Know why a test failed | `wintrace diagnose TestResults` | With `high` confidence, apply the fix. Otherwise read the `.md` and screenshot next to the trace. |
| See more of the failing step | `wintrace inspect TestResults` | `--tree` for the whole UI tree, `--extract <dir>` for screenshots, `--step N` for another step. |
| Triage a whole run | `wintrace report TestResults --history <archive>` | Fix the biggest cause first. |
| Find locators for a new test | `wintrace snapshot --window "<title>" --find <text>` | Check each with `--verify accessibilityid=<id>`: use it only if it matches 1 element. |
| Add WinTrace to a project | [the recipe below](#adding-wintrace-to-a-test-project) | Verify with one failing test. |

Add `--json` to any command for structured output ([fields](json-output.md)).

The rest of this page covers:

1. [Adding WinTrace to a test project](#adding-wintrace-to-a-test-project) when a user asks for it.
2. [Debugging a failed test from its trace](#debugging-a-failed-test-from-its-trace) without a browser.
3. [Writing new tests with real locators](#writing-new-tests-with-real-locators) from the running application.

Ready-made Claude Code skills for 2 and 3 are in
[integrations/claude-code](https://github.com/TugaInVegas/WinTrace/tree/main/integrations); copy them into the
project's `.claude/skills/`.

## Adding WinTrace to a test project

### 1. Inspect the project

Find, before changing anything:

| Question | Where to look |
|---|---|
| Test framework | `PackageReference` in the test `.csproj`: `MSTest.TestFramework`, `NUnit` or `xunit`. |
| Driver | `Appium.WebDriver` (WinAppDriver, NovaWindowsDriver) → use `WinTrace.Appium`. FlaUI or another tool → write an `ITraceSource` ([adapters](adapters.md)). |
| Where the driver lives | A base test class, a fixture, or a static helper that creates the session. |
| Shared setup/teardown | A base class with `[TestInitialize]`/`[TestCleanup]`, `[SetUp]`/`[TearDown]`, or a constructor/`Dispose`. |
| Central interaction helpers | Methods most tests call to find, click or type (for example `ClickElement(By)`, page objects). |

If the project has no base class and many test classes, ask the user before introducing one.

### 2. Install

```
dotnet add <path/to/Tests.csproj> package WinTrace.Appium
```

Requires `Appium.WebDriver` 4.x (already present in Appium-based projects). Target framework: .NET 8 or later
for `WinTrace.Appium`; `WinTrace.Core` alone is netstandard2.0.

### 3. Create and finish one session per test

Put this in the shared setup/teardown. `() => Driver` must return the project's current driver instance;
it is read lazily, so it can be created later in setup or replaced during the test.

**MSTest**

```csharp
using WinTrace;
using WinTrace.Appium;

protected TraceSession Trace = null!;

[TestInitialize]
public void StartTrace() =>
    Trace = new TraceSession(TestContext.TestName!, new AppiumTraceSource(() => Driver));

[TestCleanup]
public void FinishTrace() =>
    Trace.Finish(TestContext.CurrentTestOutcome != UnitTestOutcome.Passed, TestContext.AddResultFile);
```

**NUnit**

```csharp
[SetUp]
public void StartTrace() =>
    Trace = new TraceSession(TestContext.CurrentContext.Test.Name, new AppiumTraceSource(() => Driver));

[TearDown]
public void FinishTrace() =>
    Trace.Finish(TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Failed,
                 path => TestContext.AddTestAttachment(path));
```

**xUnit** has no outcome API: set a `_passed = true` flag as the last line of each test and call
`Trace.Finish(!_passed)` in `Dispose()`. See [getting started](getting-started.md#xunit).

Optional, recommended for suites run in CI:

```csharp
[AssemblyInitialize]
public static void RecoverAbandonedTraces(TestContext _) =>
    TraceSession.RecoverAbandoned("TestResults/WinTrace");   // traces of tests a crash or timeout cut short
```

and, in the setup, `Trace.Recorder.SetContext("<key>", value)` for the data a test uses (environment, record ids), and
`SavePassedSummary = true` on the session when runs are archived for `wintrace report --history`.

`Finish` only writes files (screenshots are taken during the steps), so it can run anywhere in the teardown,
including after the driver is closed. Put it last, in a `finally`, after a Playwright trace was saved and imported
(see [Playwright](playwright.md)) and after any external screen recorder stopped. The exception is
`TraceSession.StartVideo`: `Finish` stops that recording itself.

### 4. Record steps

Nothing is recorded until code calls the recorder. Prefer few, high-value edits:

1. **Central helpers first.** If tests go through helpers such as `Click(By by)`, change only the helper:

   ```csharp
   public void Click(By by) =>
       Trace.Recorder.Step("click", by.ToString(), () => Driver.FindElement(by).Click());
   ```

2. **Page-object methods** that represent a user action: wrap the body in `Trace.Recorder.Step(...)`.
3. **Direct calls** in tests: `Trace.Recorder.Click(Trace.Recorder.Find(Driver, by))`.
4. Use `using (Trace.Recorder.Group("Login")) { ... }` around logical phases.
5. **Drop-in replacements** where wrapping is awkward: `element.ClickTraced()`, `SendKeysTraced(...)`,
   `driver.FindElementTraced(by)` (record on the running test's trace, plain calls otherwise).
6. **Frequent probes and polling waits** (expected to miss sometimes): `Step(..., Capture.None, ...)` or
   `Log("...")`, so a miss does not take screenshots and a UI tree.

Pass values typed into password fields through `SendKeys(element, text, sensitive: true)` or a step whose
target contains "password"; WinTrace then stores `***`.

### 5. Keep these rules

- Do **not** set `Snapshots = SnapshotMode.Always` on WinAppDriver projects unless the user asks: it can add
  tens of seconds per step.
- Do **not** catch or swallow exceptions to record them; `Step` records and rethrows by itself.
- Call `Finish` with the real outcome from the test framework; it drives the passed/failed status of the trace.
- Do **not** change test outcomes, retries or timeouts as part of the integration.
- Add the output folder (`TestResults/`) to `.gitignore` if it is not ignored already.
- Keep the integration in one commit that the user can review: package reference, setup/teardown, wrapped helpers.

### 6. Verify

1. `dotnet build` the test project.
2. Run one test that fails, or temporarily set `SaveOnlyOnFailure = false` on the session and run one test.
3. Check that `TestResults/WinTrace/*.zip` and `.html` exist next to the test binaries (usually under
   `bin/<Configuration>/<TargetFramework>/`).
4. `wintrace summary <zip>` should list the steps you wrapped. Revert any temporary `SaveOnlyOnFailure` change.

Running UI tests needs a Windows machine with an interactive desktop and the driver running. If you cannot
run them, say so and leave verification steps for the user.

## Debugging a failed test from its trace

**Start with `wintrace diagnose <trace.zip|folder>`.** It answers in about 300 to 900 tokens what the rest of the
trace says in thousands: the cause (a stable code such as `locator-typo`, `timing` or `other-window`), how sure it
is, the fix (for a mistyped locator, the exact value to replace and the file and line), the error, and only the part
of the UI tree that matters, with refs like `e15`:

```
FAILED  step #65 click By.AccessibilityId: btnSav  (group: Save)
Code:     OrderPage.cs:45 ← EditOrderTests.cs:31
Cause:    locator-typo (high) - No element has "btnSav"; the closest is Button "Save" id=btnSave (e15) (86% alike).
Fix:      Replace "btnSav" with "btnSave" in OrderPage.cs:45 (MobileBy.AccessibilityId("btnSave") is unique in this window).
Error:    NoSuchElementException: An element could not be located on the page using the given search parameters.
UI at the failure (256 elements; the part that matters):
e0 Window "Orders" id=OrdersWindow
  e12 ToolBar id=toolbar
    e14 Button "Open" id=btnOpen
    e15 Button "Save" id=btnSave  <- 86% match
    ... 4 more
More:     wintrace snapshot --window <title> --verify "accessibilityid=btnSave" (check the fix on the live app)
More:     wintrace inspect <file> --step 65 (stack trace, timings; --extract <dir> for the screenshot, --tree for all 256 UI elements)
```

`--json` gives the same as one line (`cause`, `confidence`, `summary`, `fix`, `locatorFix` with `oldValue`, `newValue`,
`callSite`, `ui`, `evidence[]`, `next[]`); `--max-tokens <n>` sets the size of the UI part (default 600). Open the
screenshot or the full tree only when the diagnosis is not enough.

| Cause | What it means | Usual fix |
|---|---|---|
| `locator-typo` | No element matches; one is a close match (typo or renamed AutomationId/Name). | Apply `locatorFix`: replace `oldValue` with `newValue` at `callSite`; check with `snapshot --verify`. |
| `element-ambiguous` | The locator matches several elements; the lookup may have taken another. | Use the unique locator given, or scope to the container. |
| `timing` | The element was there when the failure was captured: it appeared after the lookup gave up. | An explicit wait for it, not a longer sleep. |
| `element-disabled` / `element-offscreen` / `element-not-interactable` | Found, but disabled, off screen, or covered. | Wait for it to be enabled / scroll it into view / close what covers it. |
| `other-window` | Not in the window the driver searched; the app had another window open. | Handle or switch to that window (dialog, popup). |
| `no-effect` | Never appeared, and the step before did not change the screen. | Fix that earlier step (wait before clicking, or click something else). |
| `element-missing` | Nothing in the UI is or resembles it. | Look at the screenshot: another page or tab, or a step that did not run. |
| `app-busy` / `app-crashed` | The app was not responding or busy / had exited. | Wait for the app / look for a crash; not a locator problem. |
| `driver-lost` | The WinAppDriver/Appium session was gone. | Check the driver and teardown; not a locator problem. |
| `environment` | Locked or non-interactive desktop. | Fix the machine; not the test. |
| `assertion` | Every step passed; a check after them failed. | Compare the expected value with the last screenshot. |
| `stale-element` | The element was rebuilt after it was found. | Find it again right before using it. |
| `web-step` | A Playwright step failed. | Read the error and browser lines; open the Playwright trace for DOM and network. |
| `no-locator` / `step-error` / `aborted` | No locator recorded / another exception / the run stopped. | Read the error and the code at `location`. |

Every failed test also leaves, next to its `*_failed.zip`:

- `*_failed.md`: the same diagnosis at the top, then the failing step, error, similar elements, the test's own
  stack frames, and the steps that led to the failure. No tool needed.
- `*_failed.png` (or `.jpg`): the screenshot at the failure, for agents that can read images.

Each step records the code that issued it (`UiHelpers.cs:120 ← CustomerPage.cs:55 ← CustomerTests.cs:42`), so
you can open the right file and line directly. Environment warnings at the top of the `.md` (locked screen,
non-interactive session) mean the failure is probably not in the test code.

After a full run, start with `wintrace report <folder> --history <archive>`: it groups failures by cause and marks
each one new, recurring or intermittent, and (when passed tests write light traces) shows where each failure first
differs from the last passing run and which steps got slower. Fix one cause, not ten symptoms.

A test that crashed, timed out or was stopped has no trace yet: `wintrace recover <folder>` writes a `*_aborted`
trace from its live copy, with the step that was running marked *Unfinished*. During a long run,
`wintrace tail <folder> --follow` shows the current step and how long it has been running.

For more, install the CLI once: `dotnet tool install -g WinTrace.Cli`. Every command takes a trace file (`.zip`, or
the `.html` when the zip was not kept) **or a folder** (it then uses the newest failed trace under it).

```
wintrace diagnose <trace.zip|folder>       # why it failed and what to change: read this first
wintrace list TestResults --failed         # failed traces after a run, newest first, with the failing step
wintrace summary <trace.zip|folder>        # every step, FAIL marks, exit code 1 if the test failed
wintrace inspect <trace.zip>               # the step where the test failed, in detail
wintrace inspect <trace.zip> --tree        # ... plus the UI tree as indented text
wintrace inspect <trace.zip> --extract out # ... and save its screenshots (add --all for every step)
wintrace inspect <trace.zip> --step 4      # any other step
```

Add `--json` to `diagnose`, `summary` or `inspect` for structured output (fields: `seq`, `kind`, `name`, `target`,
`group`, `durationMs`, `error`, `errorDetail`, `params`, `similarElements[]` with `score`, `element`,
`locator`, `locatorUnique`, `locatorMatches`, and `uiTree` with `--tree`). Check `schemaVersion` first; see
[json-output.md](json-output.md).

When `diagnose` is not enough, read the `inspect` output like this:

| What `inspect` shows | Likely cause | Typical fix |
|---|---|---|
| `similarElements` with a high score (≥ 80%) | Typo or renamed AutomationId/Name | Use the suggested locator. If `locatorUnique` is false, it matches several elements: scope it to a parent or verify with `wintrace snapshot --verify`. |
| No similar elements, but a UI tree | Element not there yet, or in another window | Add an explicit wait; attach to the right window. |
| No UI tree and no screenshots | Driver session was gone | Look at the step before; check the app did not crash. |
| "The test failed outside the recorded steps" | An assertion or code outside any step failed | Read the failure message; the last recorded step shows the state before it. |
| `Cause: failed in nested step #N` | The failure happened inside a nested step | Read step #N: its stack trace and capture are shown. |
| Error on a step that passed before | App state differs (dialog, focus, data) | Look at the before/after screenshots of the previous steps. |
| `Observed: app NOT RESPONDING` or high app CPU | The app was busy (loading) | Wait for the app to be ready (indicator gone, element enabled); do not change the locator. |
| `Previous: ... left the screen unchanged` | The action before the failure did not take effect (a click while busy, a menu that did not open) | Wait before that action, or wait for its effect and retry it once. |
| `Other windows of the app` lists a popup | The element may be in that popup, not the main window | Find it in the popup (separate top-level window). |
| Steps marked `missed (recovered)` | `Capture.None` probes that threw and were handled | Not the failure; ignore. |

Prefer `MobileBy.AccessibilityId` locators over XPath: XPath is slow on WinAppDriver.

### Tests that also use Playwright

When the project merges Playwright traces ([how](playwright.md)), web steps appear as `[web]` in the `.md`,
`summary` and `inspect`, with the test line that issued them and Playwright's call log. Browser console errors and
failed requests are on the same timeline, which often explains a later desktop failure. For DOM details, extract
the original from `playwright/` in the zip and open it with `playwright.ps1 show-trace`. To get a Markdown report for
a web-only test: `wintrace merge <playwright trace.zip>`.

### Steps from other projects (child traces)

A step shown as `[Billing] click` or `[Billing, web] click` belongs to a child trace: code from another project that
the test called, joined under the step that ran it ([how](child-traces.md)). `diagnose` names the component and the
step that ran it (`Seen: the step is in the child trace of Billing (..., run by step #4)`); the fix usually belongs
in that project, not in the test. `summary --json` gives each step's `component` and `parentSeq` and lists
`children[]`.

## Writing new tests with real locators

Do not guess locators. With the application running under WinAppDriver (or an Appium server with
NovaWindowsDriver), read them from the live UI:

```
wintrace snapshot --window "<window title>"                  # UI tree with a suggested locator per element
wintrace snapshot --window "<window title>" --find "Save"    # elements matching or resembling "Save"
wintrace snapshot --window "<window title>" --out tree.xml --screenshot window.png --json
wintrace snapshot --session <id>                             # the session of a test paused at a breakpoint
wintrace snapshot --url http://127.0.0.1:4723 --automation-name NovaWindows --window "<title>"   # Appium 2
```

Before using a locator, measure it:

```
wintrace snapshot --window "<window title>" --verify accessibilityid=btnSave --verify "name=Customer name"
```

It prints how many elements match (use only unique ones) and the lookup time, native and as the equivalent XPath.

`--window` matches the exact title first, then a title containing the text (found through Win32 when the driver is
local, so it is quick). Sessions created by `snapshot` are
deleted when it finishes; `--session` only reads.

Then write the test with the project's existing base class, page objects and helpers, record each user action as
a step (`Step(...)` or the `...Traced()` extensions), run it, and debug failures from its trace as above.

## Snippet for a project's agent instructions

To make future agents use WinTrace in a project that already has it, add this to the project's
`AGENTS.md` or `CLAUDE.md`:

```markdown
## Desktop UI tests (WinTrace)
- A UI test failed: run `wintrace diagnose TestResults` first (needs `dotnet tool install -g WinTrace.Cli`).
  It gives the cause, the fix and the UI that matters. With `high` confidence, apply the fix.
- Otherwise read the `*_failed.md` and the failure screenshot next to the trace in `TestResults/WinTrace/`, then
  `wintrace inspect TestResults` (`--tree`, `--extract <dir> --all`) if needed. Do not re-run the test just to look.
- Many failures: `wintrace report TestResults` groups them by cause; fix one cause at a time.
- New locators come from the running app: `wintrace snapshot --window "<title>" [--find <text>]`. Never guess;
  check each with `--verify accessibilityid=<id>` (must match exactly one element).
- A run that crashed or was stopped: `wintrace recover TestResults/WinTrace`. A running test: `wintrace tail TestResults/WinTrace --follow`.
- Record new user actions as steps (`Step(...)`, `ClickTraced()`, `FindElementTraced(by)`).
```
