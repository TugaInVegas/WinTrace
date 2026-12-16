using System;
using System.Collections.Generic;

namespace WinTrace
{
    public sealed class TraceEvent
    {
        public int Seq { get; set; }
        /// <summary>action | log | error</summary>
        public string Kind { get; set; } = "action";
        public string Name { get; set; } = "";
        public string? Target { get; set; }
        public Dictionary<string, string> Params { get; set; } = new Dictionary<string, string>();
        public DateTimeOffset Start { get; set; }
        public double DurationMs { get; set; }
        public string? Error { get; set; }
        /// <summary>Full exception text (type, message, stack) when the step failed.</summary>
        public string? ErrorDetail { get; set; }
        public string? Group { get; set; }
        public string? ScreenshotBefore { get; set; }
        public string? ScreenshotAfter { get; set; }
        public string? Snapshot { get; set; }
        /// <summary>
        /// Set when the step failed because a nested step failed with the same exception: the seq of the step where
        /// it was first recorded (and captured). Steps with a cause are not counted as separate failures.
        /// </summary>
        public int? CauseSeq { get; set; }
        /// <summary>Time spent taking screenshots and the UI snapshot for this step (not part of DurationMs).</summary>
        public double? CaptureMs { get; set; }
        /// <summary>Part of <see cref="CaptureMs"/> spent on the UI snapshot.</summary>
        public double? SnapshotMs { get; set; }
        /// <summary>Where the event comes from: null for WinTrace steps, "web" for events imported from a Playwright trace.</summary>
        public string? Origin { get; set; }
        /// <summary>Source location that issued the call when known (e.g. "LoginTests.cs:42"), from Playwright stacks.</summary>
        public string? Location { get; set; }
        /// <summary>
        /// What was observed around the step, when known: "screen" ("unchanged" when the screenshot after the step equals the
        /// one before it), "appResponding" ("yes"/"no"), "appCpu" (e.g. "93%"), and anything an <see cref="IStepDiagnostics"/> adds.
        /// </summary>
        public Dictionary<string, string>? Diagnostics { get; set; }
        /// <summary>
        /// Low-signal step: a <c>Capture.None</c> probe, or a Playwright internal query (isVisible, queryCount, screenshot...).
        /// The viewer's "Hide noise" hides these unless they are part of the test's failure.
        /// </summary>
        public bool? Minor { get; set; }
        /// <summary>
        /// The step this one ran inside (a step started in another step's body), when known. Lets viewers show steps as a
        /// tree and tells which step of a parent test ran a child trace's steps.
        /// </summary>
        public int? ParentSeq { get; set; }
        /// <summary>
        /// The project or library a step comes from when it was recorded by a child trace (another project's code called
        /// by this test, in process or as a separate process); null for this test's own steps. See
        /// <see cref="TraceOptions.Component"/> and <see cref="ChildTraceRef"/>.
        /// </summary>
        public string? Component { get; set; }
    }

    /// <summary>
    /// A trace recorded by another project's code while this test ran (a child trace), joined into this one: its steps
    /// are in the timeline tagged with <see cref="Component"/>, under the step that ran it.
    /// </summary>
    public sealed class ChildTraceRef
    {
        /// <summary>The project or library that recorded it (<see cref="TraceOptions.Component"/>, else its title).</summary>
        public string Component { get; set; } = "";
        /// <summary>The child trace's own title (usually its test or scenario name).</summary>
        public string Title { get; set; } = "";
        /// <summary>The child's own outcome ("passed", "failed"...), when it reported one.</summary>
        public string? Outcome { get; set; }
        /// <summary>The failure message the child reported, if any.</summary>
        public string? FailureMessage { get; set; }
        public string? TraceId { get; set; }
        /// <summary>The step of this trace that ran the child, when known.</summary>
        public int? ParentSeq { get; set; }
        /// <summary>Seq of the child's first and last event in this trace.</summary>
        public int FirstSeq { get; set; }
        public int LastSeq { get; set; }
        /// <summary>Steps (not logs) and step errors the child recorded.</summary>
        public int Steps { get; set; }
        public int Errors { get; set; }
        public DateTimeOffset Started { get; set; }
        public DateTimeOffset? Stopped { get; set; }
        /// <summary>The file it was imported from; null when it was recorded in this process.</summary>
        public string? File { get; set; }
        /// <summary>The child's test context (<see cref="TraceRecorder.SetContext"/>).</summary>
        public Dictionary<string, string> Context { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>What to capture for one step, overriding <see cref="TraceOptions"/>.</summary>
    public enum Capture
    {
        /// <summary>Follow <see cref="TraceOptions"/>.</summary>
        Default,
        /// <summary>Record name, timing and error only: no screenshots, no UI snapshot (for frequent probes and polls).</summary>
        None,
        /// <summary>Screenshots as configured, never a UI snapshot.</summary>
        Screenshots,
        /// <summary>Screenshots and a UI snapshot, even if the step succeeds.</summary>
        Full
    }

    public sealed class TraceVideo
    {
        /// <summary>Path inside trace.zip, e.g. video/screen.mp4.</summary>
        public string File { get; set; } = "";
        /// <summary>Wall-clock instant the recording started; used to sync steps with video time.</summary>
        public DateTimeOffset Started { get; set; }
        /// <summary>Length of the recording when known; lets the viewer show gaps between segments.</summary>
        public double? DurationSeconds { get; set; }
        /// <summary>Relative URL used by the HTML report when the video is not embedded (set on export).</summary>
        public string? Src { get; set; }
        /// <summary>Key of the embedded video in the HTML report's resources (set on export).</summary>
        public string? Embedded { get; set; }
    }

    public sealed class PlaywrightTraceRef
    {
        /// <summary>Path inside trace.zip, e.g. playwright/Login_failed.zip.</summary>
        public string File { get; set; } = "";
        /// <summary>Playwright version that wrote it, when known.</summary>
        public string? PlaywrightVersion { get; set; }
        /// <summary>The title given when its tracing started, if any.</summary>
        public string? Title { get; set; }
        /// <summary>Number of web actions imported from it.</summary>
        public int Actions { get; set; }
        /// <summary>Screencast frames kept in it (see <see cref="PlaywrightScreencast"/>).</summary>
        public int Frames { get; set; }
        /// <summary>Size of the trace before frames no step uses were left out; null when it is kept whole.</summary>
        public long? OriginalBytes { get; set; }
        /// <summary>Key of the embedded copy in the HTML report's resources (set on export).</summary>
        public string? Embedded { get; set; }
        /// <summary>Relative URL of the copy next to the HTML report when not embedded (set on export).</summary>
        public string? Src { get; set; }
        /// <summary>
        /// File name of the trace zip next to the HTML report that holds this Playwright trace, when the report neither
        /// embeds nor copies it (<see cref="HtmlPlaywrightTrace.FromTraceZip"/>; set on export).
        /// </summary>
        public string? InTraceZip { get; set; }
    }

    /// <summary>Which screencast frames of an imported Playwright trace are kept.</summary>
    public enum PlaywrightScreencast
    {
        /// <summary>
        /// The frames steps use as screenshots, plus one every 2 seconds for the filmstrip (default). DOM snapshots,
        /// network and console stay whole; Playwright's trace viewer opens it with a sparser filmstrip. Most of a
        /// Playwright trace is screencast frames, so this is usually a third or less of the original size.
        /// </summary>
        StepFrames,
        /// <summary>Keep the Playwright trace exactly as written.</summary>
        All
    }

    /// <summary>How the HTML report carries imported Playwright traces (for the "Playwright trace" button).</summary>
    public enum HtmlPlaywrightTrace
    {
        /// <summary>Inside the HTML, so the one file is enough (default).</summary>
        Embed,
        /// <summary>Copied to <c>&lt;name&gt;_files/</c> next to the HTML.</summary>
        Files,
        /// <summary>
        /// Not copied: the viewer reads it from the trace zip next to the HTML (asks for the file when opened from disk).
        /// The smallest HTML when the trace zip is kept or published with it.
        /// </summary>
        FromTraceZip
    }

    public sealed class TraceMetadata
    {
        public int FormatVersion { get; set; } = 1;
        public string Title { get; set; } = "";
        /// <summary>A unique id for this trace (new for each recorder); child traces point to it with <see cref="ParentTraceId"/>.</summary>
        public string? TraceId { get; set; }
        /// <summary>The project this trace was recorded by, from <see cref="TraceOptions.Component"/>; null when not set.</summary>
        public string? Component { get; set; }
        /// <summary>For a child trace written by a separate process: the trace that started it.</summary>
        public string? ParentTraceId { get; set; }
        /// <summary>For a child trace written by a separate process: the parent's step that started the process, when known.</summary>
        public int? ParentStepSeq { get; set; }
        /// <summary>Child traces joined into this one (see <see cref="ChildTraceRef"/>).</summary>
        public List<ChildTraceRef> Children { get; set; } = new List<ChildTraceRef>();
        public string Framework { get; set; } = "";
        public DateTimeOffset Started { get; set; }
        public DateTimeOffset? Stopped { get; set; }
        /// <summary>
        /// "passed" or "failed" as reported by the test framework, "aborted" for a trace recovered after the test process
        /// ended early (see <c>wintrace recover</c>); null when not reported.
        /// </summary>
        public string? Outcome { get; set; }
        /// <summary>Failure message reported with the outcome, if any.</summary>
        public string? FailureMessage { get; set; }
        public List<TraceVideo> Videos { get; set; } = new List<TraceVideo>();
        /// <summary>Test context set with <see cref="TraceRecorder.SetContext"/> (environment, data, record ids...).</summary>
        public Dictionary<string, string> Context { get; set; } = new Dictionary<string, string>();
        /// <summary>Original Playwright traces merged into this one, kept whole so they open in Playwright's own viewer.</summary>
        public List<PlaywrightTraceRef> PlaywrightTraces { get; set; } = new List<PlaywrightTraceRef>();
        /// <summary>
        /// Desktop environment at the start (screen, scaling, session, input desktop...) and <c>desktopAtEnd</c>, when
        /// known. See <see cref="TraceAnalysis.EnvironmentWarnings"/>.
        /// </summary>
        public Dictionary<string, string> Environment { get; set; } = new Dictionary<string, string>();
        public string Machine { get; set; } = System.Environment.MachineName;
        public string Os { get; set; } = System.Environment.OSVersion.ToString();
    }

    public enum SnapshotMode { Off, OnError, Always }

    public sealed class TraceOptions
    {
        public string Title { get; set; } = "WinTrace";
        public string Framework { get; set; } = "";
        public bool Screenshots { get; set; } = true;
        /// <summary>Also capture a screenshot before each step. Turn off to halve capture cost on slow drivers.</summary>
        public bool ScreenshotBefore { get; set; } = true;
        /// <summary>UI-tree snapshots can be very slow on WinAppDriver (tens of seconds); default is errors only.</summary>
        public SnapshotMode Snapshots { get; set; } = SnapshotMode.OnError;
        /// <summary>
        /// Stop waiting for a UI snapshot after this long and record the step without it (null: no limit).
        /// The driver may still finish the request in the background before it answers the next command.
        /// </summary>
        public TimeSpan? SnapshotTimeout { get; set; }
        /// <summary>
        /// Record which code issued each step (e.g. "UiHelpers.cs:120 ← CustomerPage.cs:55 ← CustomerTests.cs:42"),
        /// from the call stack, skipping WinTrace, framework code and methods or types marked
        /// <c>[StackTraceHidden]</c> or <c>[DebuggerStepThrough]</c> (mark your own tracing helpers that way).
        /// Needs PDB files next to the test assemblies (the default for Debug and Release builds). Default true.
        /// </summary>
        public bool CaptureCallSite { get; set; } = true;
        /// <summary>How many of your own frames to keep in a step's call site (default 3).</summary>
        public int CallSiteDepth { get; set; } = 3;
        /// <summary>
        /// Types or namespaces (full-name prefixes, e.g. "MyTests.Infrastructure.") to leave out of call sites, for helpers
        /// you cannot mark with <c>[StackTraceHidden]</c> / <c>[DebuggerStepThrough]</c>.
        /// </summary>
        public ISet<string> CallSiteSkip { get; set; } = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Record the desktop environment (screen, scaling, session, lock screen) at the start and end (default true).</summary>
        public bool CaptureEnvironment { get; set; } = true;
        /// <summary>
        /// Case-insensitive substrings. A param whose name matches is replaced with ***; when the step
        /// target matches (e.g. "Password box"), all of that step's params are replaced.
        /// </summary>
        public ISet<string> RedactParams { get; set; } =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "password", "secret", "token" };
        /// <summary>
        /// Which screencast frames of imported Playwright traces to keep (default
        /// <see cref="WinTrace.PlaywrightScreencast.StepFrames"/>: the ones steps use, plus one every 2 seconds).
        /// </summary>
        public PlaywrightScreencast PlaywrightScreencast { get; set; } = PlaywrightScreencast.StepFrames;
        /// <summary>
        /// The name of the project or library recording this trace (e.g. "Billing"). When its traces run inside another
        /// project's test, as child traces, their steps are tagged with it in the parent's trace. Default null (the title
        /// is used for child traces).
        /// </summary>
        public string? Component { get; set; }
        /// <summary>
        /// When a <see cref="TraceSession"/> starts inside a step of another trace in the same process (this project's code
        /// called from another project's test step), record into that trace as a child (default true) instead of writing
        /// a trace of its own.
        /// </summary>
        public bool JoinParentTrace { get; set; } = true;
    }

    /// <summary>
    /// Optional for an <see cref="ITraceSource"/>: observations around each step (is the app responding, CPU...). The
    /// recorder calls <see cref="BeginStep"/> before the step body and <see cref="EndStep"/> right after it. Must not throw.
    /// </summary>
    public interface IStepDiagnostics
    {
        object? BeginStep();
        IDictionary<string, string>? EndStep(object? state);
    }

    /// <summary>Implement per automation framework: how to grab a PNG and a UI-tree snapshot.</summary>
    public interface ITraceSource
    {
        byte[]? CaptureScreenshot();
        /// <summary>Serialized UI tree (XML or JSON); null if unavailable.</summary>
        string? CaptureSnapshot();
    }
}
