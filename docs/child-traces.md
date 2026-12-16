# Traces across projects (child traces)

A test often calls code owned by another project: a shared library of UI steps, a package that runs a web scenario,
or a helper process. Child traces put that work in the caller's trace, under the step that ran it, so a person or an
agent reads one timeline and the diagnosis points at the step that really failed, wherever it ran.

Each joined step keeps its screenshots, UI tree and Playwright trace, gets a `component` name (shown as a coloured
badge in the viewer and as `[Billing]` in text output) and a `parentSeq` (the step it ran in). The trace lists each
child in `children` with its title, outcome and step range.

| Where the other code runs | What it records | How it joins |
|---|---|---|
| Same process, WinTrace | Its own `TraceSession` | Automatically, when the session starts inside a step of yours |
| Same process, another tool | Steps through your recorder, or its own files | `Component(...)`, `StartStep(...)`, or import its files |
| Another process, WinTrace | Its own `TraceSession` | Pass `ChildProcessEnvironment(dir)`, then `ImportChildTraces(dir)` |
| Any, already saved | WinTrace zips or Playwright `trace.zip` files | `ImportChildTraces(dir)` or `ImportChildTrace(file)`, or `wintrace merge --as-children` afterwards |

## Same process, both use WinTrace

Nothing to configure. A `TraceSession` started while a step of another trace is running in the same async flow is a
child: its steps go into that trace under the running step, it writes no files of its own, and when it finishes the
outer trace is `TraceRecorder.Current` again.

```csharp
// The caller's test
session.Recorder.Step("create invoice", "Billing", () => billing.CreateInvoice(customer));

// Inside the other project's library: unchanged, it records as it always does
var child = new TraceSession("Create invoice", source, options: new TraceOptions { Component = "Billing" });
try { child.Recorder.Step("click", "btnSave", () => save.Click()); child.Finish(false); }
catch { child.Finish(true); throw; }
```

If the library fails, the caller's step fails with the same exception and points to the library's step
(`causeSeq`), so `wintrace diagnose` reports `step #12 [Billing] click btnSave`.

A session started outside any step stays separate (tests that run one after another in the same flow). Set
`TraceOptions.JoinParentTrace = false` to keep a session separate even inside a step.

## Same process, the other code does not use WinTrace

- Tag your own steps: `using (rec.Component("Billing")) { ... }` marks the steps recorded inside it.
- The other runner reports progress through callbacks (step started / step finished): open a step in one and end it
  in the other.

```csharp
TraceRecorder.TraceStep? running = null;
runner.StepStarted += (_, s) => running = rec.StartStep(s.Name, "scenario");
runner.StepFinished += (_, s) => { if (s.Error != null) running?.Fail(s.Error); else running?.Complete(); };
```

`rec.CurrentStepSeq` is the step running now, for code that wants to pass it on.

## Another process

Give the child process the trace directory and the running step through environment variables, then import what
it saved. A `TraceSession` in the child process picks the variables up on its own; it always saves its zip there,
passed or failed.

```csharp
await rec.StepAsync("run import job", "importer.exe", async () =>
{
    var psi = new ProcessStartInfo("importer.exe");
    foreach (var kv in rec.ChildProcessEnvironment(childDir)) psi.Environment[kv.Key] = kv.Value;
    await Process.Start(psi)!.WaitForExitAsync();
    rec.ImportChildTraces(childDir);   // inside the step: the child goes under it
});
```

The variables are `WINTRACE_CHILD_DIR`, `WINTRACE_PARENT_TRACE` and `WINTRACE_PARENT_STEP`.

## Files saved by another tool (Playwright traces)

Many runners save one Playwright `trace.zip` per scenario step, in a folder per step. Import the run folder after the
call returns; the traces become one child trace, with a step per Playwright trace (named after the trace's title,
else its folder) holding its web actions:

```
run-42/
  01-login/trace.zip
  02-pay/trace.zip        failed
  scenario.log            ignored
```

```csharp
var output = await rec.StepAsync("pay invoice on the web", "checkout", () => checkout.RunAsync());
rec.ImportChildTraces(output.Folder, "Web shop");
```

`ImportChildTraces(dir, component)` searches the folder and its sub-folders, joins each WinTrace trace as its own
child and all Playwright traces as one, skips files it already joined and anything that is not a trace, and returns
how many children it joined. `ImportChildTrace(file)` joins one file. Neither throws for a bad file: the problem is
logged in the trace.

The child goes under the step running when you import it. Imported later, it goes under the step whose time span
covers most of it (or the step a WinTrace child names), and the steps are kept in time order.

## After the run, from the command line

```powershell
wintrace merge parent.zip child1.zip child2.zip --as-children [--component Billing] [--out joined.zip]
```

## Reading a joined trace

- Viewer: child steps are nested under the step that ran them (click ▾ to fold), with a badge per component, a
  component filter, a stripe in the component's colour on the timeline and *From Billing (child trace "...")* on
  the step. Trace info lists the child traces. Each Playwright trace opens in Playwright's viewer.
- `wintrace diagnose`: the failing step with its component (`step #12 [Billing] click`) and the line
  `Seen: the step is in the child trace of Billing ("Create invoice", run by step #4)`.
- `wintrace summary --json`: each step has `component` and `parentSeq`; `children[]` lists the child traces.
- `.md` report: a `Child trace:` line per child at the top, and `[Billing]` before child steps.
- `wintrace report`: a run report counts a joined child once, inside its parent.

See [trace-format.md](trace-format.md) for the fields.
