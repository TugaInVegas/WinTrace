# Trace format

A trace is a zip file. The format is versioned by `formatVersion` in `trace.json` (currently `1`).
`TraceReader.Read` in WinTrace.Core loads it.

```
trace.zip
├── trace.json          metadata
├── events.ndjson       one JSON event per line, ordered by seq
├── resources/<sha1>.png   screenshots (.png, or .jpg when compressed), named by content hash (stored once)
├── snapshots/<sha1>.xml   UI trees (.json or .txt when not XML)
├── video/<name>.mp4       optional screen recording, one file per segment
└── playwright/<name>.zip  optional Playwright traces merged into this one
```

A resource id of the form `playwright/<name>.zip!<entry>` (for example
`playwright/web.zip!screencast/page@1-12.jpeg`) points at an entry inside a merged Playwright trace instead of a
copy: the step pictures of web steps are read from the Playwright screencast. `TraceReader` and
`TraceResources.Get` resolve these ids; `LoadedTrace.Resource(id)` does both.

The HTML report holds the same trace (`const D=` in its script), and `TraceReader.Read` reads an `.html` too.

## trace.json

| Field | Type | Meaning |
|---|---|---|
| `formatVersion` | int | Format version. |
| `title` | string | Test name or title. |
| `framework` | string | Free text, e.g. driver name. |
| `started`, `stopped` | ISO 8601 | Trace start and end (UTC). |
| `outcome` | string? | `passed` or `failed` as reported by the test framework, or `aborted` for a trace recovered from an unfinished test (`wintrace recover`); absent in traces where it was not reported. |
| `context` | object | Test context set with `SetContext` (environment, record ids...), string values. |
| `failureMessage` | string? | Failure message reported with the outcome. |
| `environment` | object | Desktop environment: `screen`, `monitors`, `scaling`, `session`, `interactive`, `desktop` (input desktop at the start; `Winlogon` = lock screen) and `desktopAtEnd`, when known. |
| `traceId` | string? | Unique id of this trace (child traces name their parent by it). |
| `component` | string? | `TraceOptions.Component`: the project or part of the system that recorded the trace. |
| `parentTraceId`, `parentStepSeq` | string?, int? | Set on a trace saved by a child process: the trace and step that ran it. |
| `children` | array | Child traces joined into this one ([child-traces.md](child-traces.md)): `{ component, title, outcome?, failureMessage?, traceId?, parentSeq?, firstSeq, lastSeq, steps, errors, started, stopped?, file?, context }`. `parentSeq` = the step that ran it; `firstSeq`..`lastSeq` = the range of its steps. |
| `playwrightTraces` | array | Merged Playwright traces: `{ file, title?, playwrightVersion?, actions, frames, originalBytes? }`. `title` = the title given when tracing started. `frames` = screencast frames kept; `originalBytes` = size before unused frames were left out (absent when kept whole). |
| `videos` | array | Segments: `{ file, started, durationSeconds? }`, the path in the zip, the instant the recording started and its length when known. |
| `machine`, `os` | string | Where the trace was recorded. |

## events.ndjson

| Field | Type | Meaning |
|---|---|---|
| `seq` | int | Order of the step, starting at 1. |
| `kind` | string | `action`, `error` (the step threw) or `log`. |
| `name` | string | Step name (`click`, `type`, ...) or log message. |
| `target` | string? | Locator or label. |
| `params` | object | String parameters, with sensitive values already replaced by `***`. |
| `start` | ISO 8601 | Step start. |
| `durationMs` | number | Step duration. |
| `group` | string? | Group path, nested groups joined by ` / `. |
| `error` | string? | `ExceptionType: message`. |
| `errorDetail` | string? | Full exception text with stack trace. |
| `screenshotBefore`, `screenshotAfter`, `snapshot` | string? | Paths of resources in the zip. Log entries can have a `screenshotAfter`. |
| `origin` | string? | `web` for events imported from a Playwright trace; absent for WinTrace steps. |
| `location` | string? | Source location that issued the call: for WinTrace steps, the user frames innermost first (`UiHelpers.cs:120 ← CustomerTests.cs:42`); for web steps, Playwright's call site. |
| `causeSeq` | int? | The step failed because a nested step (`seq` = this value) failed with the same exception; it shares that step's capture and is not a separate failure. |
| `captureMs`, `snapshotMs` | number? | Time spent on screenshots and UI tree for this step, and the UI tree part of it. Not included in `durationMs`. |
| `diagnostics` | object? | What was observed around the step: `screen` (`unchanged`/`changed`), `appResponding` (`yes`/`no`), `appCpu` (per core: `100%` = one core busy, e.g. `93%`), `appRunning`, `playwright trace` (on a failed web action: the Playwright trace in the zip that holds it), and keys added by custom sources. |
| `parentSeq` | int? | The step this one ran inside: a nested `Step` call, or the step that ran a child trace. Absent at the top level. |
| `component` | string? | For steps of a child trace (or recorded inside `Component(name)`): the component they belong to. |
| `minor` | bool? | Low-signal step: a `Capture.None` probe or a Playwright internal query (`isVisible`, `queryCount`, ...). Viewers may hide it unless the test failed in it. |

UI trees captured by `AppiumTraceSource` can contain `ProcessWindow` elements at the root: other visible top-level
windows of the app's process (popups, dropdowns, dialogs), with `Name`, `ClassName`, `NativeWindowHandle` and
`x`/`y`/`width`/`height`. They are not elements of the attached window and have no locator.

A trace written by `SavePassedSummary` (`*_passed.zip`) has the same format with no resources.

A test failed when `outcome` is `failed` or `aborted`. For traces without `outcome`, readers should treat the test as failed when
any event has `kind: error` and no `causeSeq`.

Readers should ignore unknown fields: new fields may be added without changing `formatVersion`.
