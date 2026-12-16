using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinTrace
{
    /// <summary>Records actions with before/after screenshots and UI snapshots into a trace.zip.</summary>
    public sealed class TraceRecorder
    {
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        static volatile TraceRecorder? _current;
        // Per test flow (parallel tests each see their own recorder); _current is the fallback for frameworks that do not
        // flow setup's execution context into the test method.
        static readonly System.Threading.AsyncLocal<TraceRecorder?> _flowCurrent = new System.Threading.AsyncLocal<TraceRecorder?>();

        readonly object _gate = new object();
        readonly TraceOptions _options;
        readonly ITraceSource? _source;
        readonly List<TraceEvent> _events = new List<TraceEvent>();
        // Content-addressed: identical screenshots (common between consecutive steps) are stored once.
        readonly Dictionary<string, byte[]> _resources = new Dictionary<string, byte[]>();
        readonly TraceMetadata _meta;
        readonly Dictionary<string, string> _videoFiles = new Dictionary<string, string>();
        readonly List<string> _groups = new List<string>();
        // Exceptions already captured by an inner step, so outer steps do not capture the same failure again.
        // A child trace shares its parent's, so a parent step failing with a child step's exception points to it.
        ConditionalWeakTable<Exception, CapturedFailure> _captured = new ConditionalWeakTable<Exception, CapturedFailure>();
        // The step running in this async flow (any recorder's), so nested steps and child traces know their parent step.
        static readonly System.Threading.AsyncLocal<OpenStep?> _open = new System.Threading.AsyncLocal<OpenStep?>();
        static readonly System.Threading.AsyncLocal<string?> _componentScope = new System.Threading.AsyncLocal<string?>();
        int _seq;
        bool _finished;
        // Set for a child trace recorded in the parent's process (see TraceSession): joined into the parent when it ends.
        TraceRecorder? _parent;
        OpenStep? _parentStep;
        string? _parentGroup;
        readonly HashSet<string> _importedChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        LiveTraceWriter? _live;
        string? _lastScreenshot;

        public TraceRecorder(ITraceSource? source = null, TraceOptions? options = null)
        {
            _source = source;
            _options = options ?? new TraceOptions();
            _meta = new TraceMetadata
            {
                Title = _options.Title,
                Framework = _options.Framework,
                Started = DateTimeOffset.UtcNow,
                TraceId = Guid.NewGuid().ToString("N"),
                Component = string.IsNullOrWhiteSpace(_options.Component) ? null : _options.Component
            };
            if (_options.CaptureEnvironment)
                try { _meta.Environment = EnvironmentProbe.Capture(); }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
        }

        /// <summary>
        /// The recorder of the running test, set by <see cref="TraceSession"/> (null outside a traced test), so static
        /// helpers can record steps without passing the recorder around. It follows the test's async flow, so tests
        /// running in parallel each get their own recorder; where the framework does not carry the setup's context into
        /// the test, it falls back to the recorder set last.
        /// </summary>
        public static TraceRecorder? Current
        {
            get => _flowCurrent.Value ?? _current;
            set { _flowCurrent.Value = value; _current = value; }
        }

        /// <summary>Stops <paramref name="recorder"/> being <see cref="Current"/>, leaving another test's recorder in place.</summary>
        internal static void ClearCurrent(TraceRecorder recorder)
        {
            if (_flowCurrent.Value == recorder) _flowCurrent.Value = null;
            if (_current == recorder) _current = null;
        }

        public bool HasErrors { get { lock (_gate) return _events.Any(e => e.Kind == "error"); } }

        public IReadOnlyList<TraceEvent> Events { get { lock (_gate) return _events.OrderBy(e => e.Seq).ToList(); } }

        /// <summary>
        /// Attach a screen recording (e.g. from your own ffmpeg recorder). <paramref name="startedAt"/> must be the
        /// instant the recording began so the viewer can seek to each step. Call it once per segment when the recorder
        /// writes several files; pass <paramref name="duration"/> when known so the viewer can show gaps.
        /// </summary>
        public void AttachVideo(string path, DateTimeOffset startedAt, TimeSpan? duration = null)
        {
            lock (_gate)
            {
                var name = "video/" + Path.GetFileName(path);
                for (var i = 2; _videoFiles.ContainsKey(name); i++)
                    name = "video/" + Path.GetFileNameWithoutExtension(path) + "-" + i + Path.GetExtension(path);
                _meta.Videos.Add(new TraceVideo { File = name, Started = startedAt, DurationSeconds = duration?.TotalSeconds });
                _videoFiles[name] = path;
                _live?.WriteMeta(_meta);
                _live?.WriteVideos(_videoFiles);
            }
        }

        /// <summary>
        /// Merge a Playwright trace (the zip from <c>context.Tracing.StopAsync(new() { Path = ... })</c>) into this one:
        /// its actions, browser console errors and failed requests join the timeline as web events, interleaved with the
        /// desktop steps by time, and the original zip is kept so it opens in Playwright's trace viewer with DOM
        /// snapshots, network and console. Call it after tracing stopped and before the trace is saved. Never throws
        /// for an unreadable file: the problem is logged in the trace.
        /// </summary>
        public void ImportPlaywrightTrace(string path)
        {
            lock (_gate)
            {
                try
                {
                    PlaywrightTrace.Merge(_meta, _events, _resources, path, _options.RedactParams, _options.PlaywrightScreencast);
                    if (_events.Count > 0) _seq = Math.Max(_seq, _events.Max(e => e.Seq));
                    if (_live != null)
                    {
                        foreach (var kv in _resources) _live.WriteResource(kv.Key, kv.Value);
                        _live.RewriteEvents(_events);
                        _live.WriteMeta(_meta);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException)
                {
                    Log($"Playwright trace not imported ({Path.GetFileName(path)}): {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Keep a copy of the trace in <paramref name="directory"/> while the test runs (done by <see cref="TraceSession"/>),
        /// so it can be recovered if the test process ends before the trace is saved. See <see cref="TraceRecovery"/>.
        /// </summary>
        public void WriteLiveTo(string directory)
        {
            lock (_gate)
            {
                _live = new LiveTraceWriter(directory, Json);
                _live.WriteMeta(_meta);
                foreach (var kv in _resources) _live.WriteResource(kv.Key, kv.Value);
                _live.RewriteEvents(_events);
                _live.WriteVideos(_videoFiles);
            }
        }

        /// <summary>Stop the live copy and delete its folder (after the trace was saved, or nothing needed saving).</summary>
        public void DeleteLiveCopy()
        {
            lock (_gate) { _live?.Delete(); _live = null; }
        }

        /// <summary>
        /// Attach test context shown in the viewer, the .md and the run report: environment, data set, record ids...
        /// Values of keys matching <see cref="TraceOptions.RedactParams"/> are hidden.
        /// </summary>
        public void SetContext(string key, string value)
        {
            lock (_gate)
            {
                _meta.Context[key] = IsSensitive(key) ? "***" : value;
                _live?.WriteMeta(_meta);
            }
        }

        /// <summary>Record the test outcome (done by <see cref="TraceSession.Finish(bool, Action{string}, string)"/>).</summary>
        public void SetOutcome(bool failed, string? failureMessage = null)
        {
            lock (_gate)
            {
                _finished = true;
                _meta.Outcome = failed ? "failed" : "passed";
                _meta.FailureMessage = failureMessage;
                _live?.WriteMeta(_meta);
                if (_options.CaptureEnvironment && EnvironmentProbe.InputDesktopName() is string desk) _meta.Environment["desktopAtEnd"] = desk;
            }
        }

        /// <summary>The id of this trace (<see cref="TraceMetadata.TraceId"/>); child traces point to it.</summary>
        public string TraceId => _meta.TraceId!;

        /// <summary>True for the trace of a <see cref="TraceSession"/> that joined another test's trace in this process.</summary>
        public bool IsChild => _parent != null;

        /// <summary>
        /// Tag the steps and logs recorded in this async flow until the returned scope is disposed with a component name,
        /// shown like a child trace's (for a library that records into <see cref="Current"/> without a session of its own):
        /// <c>using (TraceRecorder.Current?.Component("Billing")) { ... }</c>.
        /// </summary>
        public IDisposable Component(string name)
        {
            var before = _componentScope.Value;
            _componentScope.Value = name;
            return new Scope(() => _componentScope.Value = before);
        }

        /// <summary>
        /// Environment variables to set on a child process (e.g. <c>ProcessStartInfo.Environment</c>) whose tests use
        /// WinTrace: their <see cref="TraceSession"/> saves its trace in <paramref name="directory"/> whatever the outcome,
        /// marked as a child of this trace and of the step running now. Import them with <see cref="ImportChildTraces"/>
        /// when the process has ended.
        /// </summary>
        public IDictionary<string, string> ChildProcessEnvironment(string directory)
        {
            var full = Path.GetFullPath(directory);
            Directory.CreateDirectory(full);
            var env = new Dictionary<string, string>
            {
                [ChildTraces.DirectoryVariable] = full,
                [ChildTraces.ParentTraceVariable] = TraceId
            };
            if (OpenStepSeq() is int s) env[ChildTraces.ParentStepVariable] = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return env;
        }

        /// <summary>
        /// Join the traces in <paramref name="directory"/> and its sub-folders that are not joined yet: each WinTrace trace
        /// (saved by a child process, see <see cref="ChildProcessEnvironment"/>, or by another project's tests) becomes
        /// its own child trace, oldest first; the Playwright traces (e.g. one <c>trace.zip</c> per step of a scenario run
        /// by another library) together become one child trace named <paramref name="component"/> (else the folder name),
        /// with a step per Playwright trace. Returns how many child traces were joined.
        /// </summary>
        public int ImportChildTraces(string directory, string? component = null)
        {
            if (!Directory.Exists(directory)) return 0;
            var files = Directory.GetFiles(directory, "*.zip", SearchOption.AllDirectories)
                .Where(f => { lock (_gate) return !_importedChildren.Contains(Path.GetFullPath(f)); })
                .Select(f => new { Path = f, Kind = ChildTraces.KindOf(f) }).Where(f => f.Kind != null).ToList();
            var joined = files.Where(f => f.Kind == "wintrace").Select(f => f.Path)
                .OrderBy(File.GetLastWriteTimeUtc).ThenBy(f => f, StringComparer.Ordinal)
                .Count(f => ImportChildTrace(f, component) != null);
            var playwright = files.Where(f => f.Kind == "playwright").Select(f => f.Path).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (playwright.Count > 0)
            {
                var name = Path.GetFileName(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (ImportPlaywrightChild(playwright, component ?? name, name) != null) joined++;
            }
            return joined;
        }

        /// <summary>
        /// Join a trace saved by another project's tests (a child process, another tool) into this one: a WinTrace trace
        /// keeps its steps, screenshots, UI trees and Playwright traces; a Playwright trace becomes a child with one step
        /// holding its web actions. The steps are tagged with <paramref name="component"/> (else the child's
        /// <see cref="TraceOptions.Component"/> or title) and go under the step that ran it: the step named by the child,
        /// else the step running now, else the step that was running when the child started. Never throws for an
        /// unreadable file: the problem is logged in the trace. Returns null when nothing was joined.
        /// </summary>
        public ChildTraceRef? ImportChildTrace(string path, string? component = null)
        {
            if (ChildTraces.KindOf(path) == "playwright")
                return ImportPlaywrightChild(new[] { path }, component, Path.GetFileNameWithoutExtension(path));
            LoadedTrace child;
            try
            {
                child = TraceReader.Read(path, null);
                if (child.Meta.TraceId == null && child.Events.Count == 0) throw new InvalidDataException("not a WinTrace trace");
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Log($"Child trace not imported ({Path.GetFileName(path)}): {ex.Message}");
                return null;
            }
            return JoinChild(child, component, Path.GetFileName(path), new[] { path });
        }

        ChildTraceRef? ImportPlaywrightChild(IReadOnlyList<string> zips, string? component, string title)
        {
            LoadedTrace child;
            try { child = ChildTraces.FromPlaywright(zips, title, _options.RedactParams, _options.PlaywrightScreencast); }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Log($"Child trace not imported ({title}): {ex.Message}");
                return null;
            }
            if (child.Events.Count == 0)
            {
                Log($"Child trace not imported ({title}): no Playwright actions");
                return null;
            }
            return JoinChild(child, component, zips.Count == 1 ? Path.GetFileName(zips[0]) : null, zips);
        }

        ChildTraceRef JoinChild(LoadedTrace child, string? component, string? file, IEnumerable<string> paths)
        {
            lock (_gate)
            {
                foreach (var p in paths) _importedChildren.Add(Path.GetFullPath(p));
                OpenStep? open = null;
                for (var o = _open.Value; o != null && open == null; o = o.Outer) if (o.Recorder == this) open = o;
                TraceEvent? anchor = null;
                if (child.Meta.ParentStepSeq is int named && child.Meta.ParentTraceId == _meta.TraceId)
                    for (var o = open; o != null && anchor == null; o = o.Outer) if (o.Recorder == this && o.Event.Seq == named) anchor = o.Event;
                anchor ??= open?.Event ?? ChildTraces.Anchor(_meta, _events, child.Meta, child.Events);
                var reference = ChildTraces.Join(_meta, _events, _resources, child.Meta, child.Events, child.Resources, component,
                    anchor?.Seq, anchor?.Group, _seq, file);
                // Inside a running step the child goes after it; afterwards, in time order among the finished steps.
                if (open == null) ChildTraces.SortByTime(_meta, _events);
                _seq = Math.Max(_seq, _events.Count == 0 ? 0 : _events.Max(e => e.Seq));
                LiveRewrite();
                return reference;
            }
        }

        // A TraceSession starting now joins this recorder as a child: the trace whose step is running in this async flow.
        // Only inside a step, so tests that start sessions one after another (data rows, retries) stay separate.
        internal static TraceRecorder? ParentForNewSession()
        {
            for (var o = _open.Value; o != null; o = o.Outer)
                if (!o.Recorder._finished) return o.Recorder;
            return null;
        }

        internal void AttachToParent(TraceRecorder parent)
        {
            lock (_gate)
            {
                _parent = parent;
                _captured = parent._captured;
                _meta.ParentTraceId = parent.TraceId;
                for (var o = _open.Value; o != null && _parentStep == null; o = o.Outer) if (o.Recorder == parent) _parentStep = o;
                lock (parent._gate) _parentGroup = parent.CurrentGroup();
            }
        }

        internal void SetParentProcess(string? parentTraceId, int? parentStepSeq)
        {
            lock (_gate) { _meta.ParentTraceId = parentTraceId; _meta.ParentStepSeq = parentStepSeq; _live?.WriteMeta(_meta); }
        }

        /// <summary>Ends a child session: the parent is <see cref="Current"/> again and receives the child's steps.</summary>
        internal ChildTraceRef? EndChild()
        {
            var parent = _parent;
            if (parent == null) return null;
            if (_flowCurrent.Value == this) _flowCurrent.Value = parent;
            if (_current == this) _current = parent;
            TraceMetadata meta;
            List<TraceEvent> events;
            Dictionary<string, byte[]> resources;
            lock (_gate)
            {
                _meta.Stopped ??= DateTimeOffset.UtcNow;
                meta = _meta;
                events = _events.ToList();
                resources = new Dictionary<string, byte[]>(_resources);
                _events.Clear();
            }
            lock (parent._gate)
            {
                var reference = ChildTraces.Join(parent._meta, parent._events, parent._resources, meta, events, resources, null,
                    _parentStep?.Event.Seq, _parentGroup, parent._seq, null);
                parent._seq = Math.Max(parent._seq, parent._events.Count == 0 ? 0 : parent._events.Max(e => e.Seq));
                parent.LiveRewrite();
                return reference;
            }
        }

        // Call under _gate.
        void LiveRewrite()
        {
            if (_live == null) return;
            foreach (var kv in _resources) _live.WriteResource(kv.Key, kv.Value);
            _live.RewriteEvents(_events);
            _live.WriteMeta(_meta);
        }

        /// <summary>Label subsequent actions until the returned scope is disposed. Groups nest ("Login / Submit").</summary>
        public IDisposable Group(string name)
        {
            lock (_gate) _groups.Add(name);
            return new Scope(() => { lock (_gate) { var i = _groups.LastIndexOf(name); if (i >= 0) _groups.RemoveAt(i); } });
        }

        public void Log(string message) => Log(message, screenshot: false);

        /// <summary>A log line on the timeline, optionally with a screenshot: a cheap marker for frequent events.</summary>
        public void Log(string message, bool screenshot)
        {
            var ev = new TraceEvent { Kind = "log", Name = message, Start = DateTimeOffset.UtcNow };
            if (screenshot)
            {
                var sw = Stopwatch.StartNew();
                ev.ScreenshotAfter = TryScreenshot();
                ev.CaptureMs = sw.Elapsed.TotalMilliseconds;
            }
            lock (_gate)
            {
                ev.Seq = ++_seq;
                ev.Group = CurrentGroup();
                ev.ParentSeq = OpenStepSeq();
                ev.Component = _componentScope.Value;
                _events.Add(ev);
                _live?.AppendEvent(ev);
            }
        }

        /// <summary>Run <paramref name="body"/> as a traced step. Exceptions are recorded and rethrown.</summary>
        public T Step<T>(string name, string? target, Func<T> body, IDictionary<string, string>? parameters = null) =>
            Step(name, target, Capture.Default, body, parameters);

        public void Step(string name, string? target, Action body, IDictionary<string, string>? parameters = null) =>
            Step<object?>(name, target, Capture.Default, () => { body(); return null; }, parameters);

        public void Step(string name, string? target, Capture capture, Action body, IDictionary<string, string>? parameters = null) =>
            Step<object?>(name, target, capture, () => { body(); return null; }, parameters);

        /// <summary>Run <paramref name="body"/> as a traced step, choosing what to capture for this step only.</summary>
        public T Step<T>(string name, string? target, Capture capture, Func<T> body, IDictionary<string, string>? parameters = null)
        {
            var step = BeginStep(name, target, capture, parameters);
            T result;
            try { result = body(); }
            catch (Exception ex) { CompleteStep(step, ex); throw; }
            CompleteStep(step, null);
            if (result is Task)
                Log($"step \"{name}\" returned a Task without waiting for it, so its duration and errors were not recorded: use StepAsync");
            return result;
        }

        /// <summary>
        /// Run asynchronous <paramref name="body"/> as a traced step: the step lasts until the task completes, and an
        /// exception it throws is recorded and rethrown. Use it for awaited calls (Playwright, async page objects);
        /// <c>Step(..., () =&gt; SomethingAsync())</c> would only record the start of the call.
        /// </summary>
        public Task StepAsync(string name, string? target, Func<Task> body, IDictionary<string, string>? parameters = null) =>
            StepAsync(name, target, Capture.Default, body, parameters);

        /// <summary>Like <see cref="StepAsync(string, string, Func{Task}, IDictionary{string, string})"/>, choosing what to capture.</summary>
        public Task StepAsync(string name, string? target, Capture capture, Func<Task> body, IDictionary<string, string>? parameters = null) =>
            StepAsync<object?>(name, target, capture, async () => { await body().ConfigureAwait(false); return null; }, parameters);

        /// <summary>Like <see cref="StepAsync(string, string, Func{Task}, IDictionary{string, string})"/>, returning the task's result.</summary>
        public Task<T> StepAsync<T>(string name, string? target, Func<Task<T>> body, IDictionary<string, string>? parameters = null) =>
            StepAsync(name, target, Capture.Default, body, parameters);

        /// <summary>Like <see cref="StepAsync{T}(string, string, Func{Task{T}}, IDictionary{string, string})"/>, choosing what to capture.</summary>
        public async Task<T> StepAsync<T>(string name, string? target, Capture capture, Func<Task<T>> body, IDictionary<string, string>? parameters = null)
        {
            // Begun synchronously, so the call site is still the caller's stack.
            var step = BeginStep(name, target, capture, parameters);
            T result;
            try { result = await body().ConfigureAwait(false); }
            catch (Exception ex) { CompleteStep(step, ex); throw; }
            CompleteStep(step, null);
            return result;
        }

        /// <summary>
        /// Start a step that something else ends: a callback from another runner (a scenario runner's "step
        /// started" / "step finished" hooks, a test framework's events), when the work is not one call you can wrap with
        /// <see cref="Step{T}(string, string?, Func{T}, IDictionary{string, string}?)"/>. Steps, logs and child traces
        /// started in the same async flow before it ends go under it. End it with <see cref="TraceStep.Complete"/>,
        /// <see cref="TraceStep.Fail(string)"/> or <c>Dispose</c> (passes). Prefer <c>Step</c>/<c>StepAsync</c> otherwise.
        /// </summary>
        public TraceStep StartStep(string name, string? target = null, Capture capture = Capture.Default, IDictionary<string, string>? parameters = null) =>
            new TraceStep(this, BeginStep(name, target, capture, parameters));

        /// <summary>The number (seq) of this trace's innermost step running in the current async flow, or null.</summary>
        public int? CurrentStepSeq => OpenStepSeq();

        /// <summary>A step started with <see cref="StartStep"/>; ends once.</summary>
        public sealed class TraceStep : IDisposable
        {
            readonly TraceRecorder _recorder;
            readonly RunningStep _step;
            int _ended;
            internal TraceStep(TraceRecorder recorder, object step) { _recorder = recorder; _step = (RunningStep)step; }

            /// <summary>The step's number in the trace.</summary>
            public int Seq => _step.Event.Seq;

            /// <summary>End the step: passed when <paramref name="error"/> is null, else failed with it.</summary>
            public void Complete(Exception? error = null)
            {
                if (Interlocked.Exchange(ref _ended, 1) == 0) _recorder.CompleteStep(_step, error);
            }

            /// <summary>End the step as failed with <paramref name="message"/> (when the runner reports a failure as text).</summary>
            public void Fail(string message) => Complete(new StepFailedException(message));

            /// <summary>Ends the step as passed, unless it already ended.</summary>
            public void Dispose() => Complete();
        }

        sealed class RunningStep
        {
            public TraceEvent Event = null!;
            public Capture Capture;
            public Stopwatch CaptureTime = new Stopwatch();
            public Stopwatch Duration = null!;
            public string? ScreenBefore;
            public IStepDiagnostics? Diagnostics;
            public object? DiagState;
            public OpenStep? Outer;
        }

        sealed class OpenStep
        {
            public OpenStep(TraceRecorder recorder, TraceEvent ev, OpenStep? outer) { Recorder = recorder; Event = ev; Outer = outer; }
            public TraceRecorder Recorder { get; }
            public TraceEvent Event { get; }
            public OpenStep? Outer { get; }
        }

        // The innermost step of this recorder running in this async flow.
        int? OpenStepSeq()
        {
            for (var o = _open.Value; o != null; o = o.Outer)
                if (o.Recorder == this) return o.Event.Seq;
            return null;
        }

        RunningStep BeginStep(string name, string? target, Capture capture, IDictionary<string, string>? parameters)
        {
            var ev = new TraceEvent { Name = name, Target = target, Start = DateTimeOffset.UtcNow, Minor = capture == Capture.None ? true : (bool?)null };
            lock (_gate) { ev.Seq = ++_seq; ev.Group = CurrentGroup(); ev.ParentSeq = OpenStepSeq(); ev.Component = _componentScope.Value; _live?.WriteCurrent(ev); }
            if (_options.CaptureCallSite) ev.Location = CallSite.Describe(_options.CallSiteDepth, _options.CallSiteSkip);
            if (parameters != null)
            {
                var sensitiveTarget = IsSensitive(target);
                foreach (var kv in parameters)
                    ev.Params[kv.Key] = sensitiveTarget || IsSensitive(kv.Key) ? "***" : kv.Value;
            }

            var step = new RunningStep { Event = ev, Capture = capture, Outer = _open.Value };
            _open.Value = new OpenStep(this, ev, step.Outer);
            if (capture != Capture.None && _options.ScreenshotBefore)
            {
                step.CaptureTime.Start();
                ev.ScreenshotBefore = TryScreenshot();
                step.CaptureTime.Stop();
            }

            // The screen before the step: this step's own screenshot, or the last one taken (to tell "nothing changed").
            lock (_gate) step.ScreenBefore = ev.ScreenshotBefore ?? _lastScreenshot;
            step.Diagnostics = _source as IStepDiagnostics;
            if (step.Diagnostics != null && capture != Capture.None)
                try { step.DiagState = step.Diagnostics.BeginStep(); } catch (Exception ex) when (!(ex is OutOfMemoryException)) { step.Diagnostics = null; }
            else step.Diagnostics = null;
            step.Duration = Stopwatch.StartNew();
            return step;
        }

        void CompleteStep(RunningStep step, Exception? ex)
        {
            step.Duration.Stop();
            // Steps ended by a callback may end in another async flow: only unwind a flow this step is open in.
            for (var o = _open.Value; o != null; o = o.Outer)
                if (o.Event == step.Event) { _open.Value = step.Outer; break; }
            var ev = step.Event;
            var capture = step.Capture;
            Exception? firstFailure = null, takeOver = null;
            var alreadyCaptured = false;
            if (ex != null)
            {
                ev.Kind = "error";
                ev.Error = ex.GetType().Name + ": " + ex.Message;
                var cause = FindCaptured(ex);
                if (cause != null && cause.HasCapture)
                {
                    // The same failure, propagating from a nested step: reuse its capture instead of taking another.
                    alreadyCaptured = true;
                    ev.CauseSeq = cause.Event.Seq;
                    ev.ScreenshotAfter = cause.ScreenshotAfter;
                }
                else if (cause != null)
                {
                    // The nested step that failed captured nothing (e.g. Capture.None probe): this step captures for it.
                    ev.CauseSeq = cause.Event.Seq;
                    takeOver = ex;
                }
                else
                {
                    ev.ErrorDetail = ex.ToString();
                    firstFailure = ex;
                }
            }

            ev.DurationMs = step.Duration.Elapsed.TotalMilliseconds;
            if (step.Diagnostics != null)
                try
                {
                    if (step.Diagnostics.EndStep(step.DiagState) is IDictionary<string, string> d && d.Count > 0)
                        foreach (var kv in d) (ev.Diagnostics ??= new Dictionary<string, string>())[kv.Key] = kv.Value;
                }
                catch (Exception e) when (!(e is OutOfMemoryException)) { }
            var captureTime = step.CaptureTime;
            if (!alreadyCaptured && capture != Capture.None)
            {
                captureTime.Start();
                ev.ScreenshotAfter = TryScreenshot();
                if (ev.ScreenshotAfter != null && step.ScreenBefore != null)
                    (ev.Diagnostics ??= new Dictionary<string, string>())["screen"] = ev.ScreenshotAfter == step.ScreenBefore ? "unchanged" : "changed";
                var wantSnapshot = capture == Capture.Full
                    || (capture == Capture.Default && (_options.Snapshots == SnapshotMode.Always
                        || (_options.Snapshots == SnapshotMode.OnError && ev.Kind == "error")));
                if (wantSnapshot)
                {
                    var snap = Stopwatch.StartNew();
                    ev.Snapshot = TrySnapshot();
                    ev.SnapshotMs = snap.Elapsed.TotalMilliseconds;
                }
                captureTime.Stop();
            }
            if (captureTime.ElapsedTicks > 0) ev.CaptureMs = captureTime.Elapsed.TotalMilliseconds;
            var registered = firstFailure ?? takeOver;
            if (registered != null)
            {
                var hasCapture = ev.ScreenshotAfter != null || ev.Snapshot != null;
                lock (_gate)
                {
                    _captured.Remove(registered);
                    _captured.Add(registered, new CapturedFailure(ev, ev.ScreenshotAfter, hasCapture));
                }
            }
            lock (_gate)
            {
                _events.Add(ev);
                _live?.AppendEvent(ev);
                _live?.ClearCurrent();
            }
        }

        CapturedFailure? FindCaptured(Exception ex)
        {
            lock (_gate)
                for (var e = ex; e != null; e = e.InnerException)
                    if (_captured.TryGetValue(e, out var c)) return c;
            return null;
        }

        string? CurrentGroup() => _groups.Count == 0 ? null : string.Join(" / ", _groups);

        bool IsSensitive(string? text) =>
            text != null && _options.RedactParams.Any(p => text.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);

        string? TryScreenshot()
        {
            if (!_options.Screenshots || _source == null) return null;
            try
            {
                var image = _source.CaptureScreenshot();
                if (image == null) return null;
                var id = AddResource("resources", ImageExtension(image), image);
                lock (_gate) _lastScreenshot = id;
                return id;
            }
            catch (Exception ex) { Log("screenshot failed: " + ex.Message); return null; }
        }

        // Sources may return PNG or a compressed format (see WinTrace.Appium ScreenshotCompression).
        static string ImageExtension(byte[] b) =>
            b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8 ? ".jpg" : ".png";

        string? TrySnapshot()
        {
            if (_source == null) return null;
            try
            {
                string? s;
                if (_options.SnapshotTimeout is TimeSpan timeout)
                {
                    var task = Task.Run(() => _source.CaptureSnapshot());
                    if (!task.Wait(timeout))
                    {
                        task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                        Log($"snapshot skipped: took longer than {timeout.TotalSeconds:0.#} s (TraceOptions.SnapshotTimeout)");
                        return null;
                    }
                    s = task.GetAwaiter().GetResult();
                }
                else s = _source.CaptureSnapshot();
                if (s == null) return null;
                var head = s.TrimStart();
                var ext = head.StartsWith("<") ? ".xml" : head.StartsWith("{") || head.StartsWith("[") ? ".json" : ".txt";
                return AddResource("snapshots", ext, Encoding.UTF8.GetBytes(s));
            }
            catch (Exception ex) { Log("snapshot failed: " + ex.Message); return null; }
        }

        string AddResource(string folder, string ext, byte[] data)
        {
            string hash;
            using (var sha = SHA1.Create()) hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            var path = $"{folder}/{hash}{ext}";
            lock (_gate)
                if (!_resources.ContainsKey(path))
                {
                    _resources[path] = data;
                    _live?.WriteResource(path, data);
                }
            return path;
        }

        internal byte[]? GetResource(string id) => TraceResources.Get(RawResource, id);

        byte[]? RawResource(string id) { lock (_gate) return _resources.TryGetValue(id, out var b) ? b : null; }

        /// <summary>A copy of the trace metadata (title, start, outcome, videos...).</summary>
        public TraceMetadata GetMetadata()
        {
            lock (_gate) return JsonSerializer.Deserialize<TraceMetadata>(JsonSerializer.Serialize(_meta, Json), Json)!;
        }

        /// <summary>
        /// Write a light trace.zip with the metadata and steps only (no screenshots, UI trees, videos or Playwright traces),
        /// for comparing runs. Returns the path.
        /// </summary>
        public string SaveSummary(string path)
        {
            lock (_gate)
            {
                var meta = JsonSerializer.Deserialize<TraceMetadata>(JsonSerializer.Serialize(_meta, Json), Json)!;
                meta.Stopped = DateTimeOffset.UtcNow;
                meta.Videos.Clear();
                meta.PlaywrightTraces.Clear();
                var events = _events.Select(e =>
                {
                    var c = JsonSerializer.Deserialize<TraceEvent>(JsonSerializer.Serialize(e, Json), Json)!;
                    c.ScreenshotBefore = c.ScreenshotAfter = c.Snapshot = null;
                    return c;
                }).ToList();
                return TraceArchive.Write(path, meta, events, Array.Empty<KeyValuePair<string, byte[]>>());
            }
        }

        /// <summary>Write trace.zip (trace.json, events.ndjson, resources/, snapshots/, video/).</summary>
        public string Save(string path)
        {
            lock (_gate)
            {
                _meta.Stopped = DateTimeOffset.UtcNow;
                return TraceArchive.Write(path, _meta, _events, _resources, _videoFiles);
            }
        }

        /// <summary>
        /// Write a self-contained HTML report (no server, no dependencies). Videos are embedded so the single file
        /// works as a CI attachment; pass <paramref name="embedVideo"/> false to write them next to the report instead.
        /// </summary>
        public string SaveHtml(string path, bool embedVideo = true) => ExportHtml(path, embedVideo)[0];

        /// <summary>
        /// Like <see cref="SaveHtml"/>, choosing separately whether videos and Playwright traces are embedded; returns every
        /// file written (the HTML first, then anything copied next to it).
        /// </summary>
        public IReadOnlyList<string> ExportHtml(string path, bool embedVideo, bool embedPlaywrightTraces) =>
            ExportHtml(path, embedVideo, embedPlaywrightTraces ? HtmlPlaywrightTrace.Embed : HtmlPlaywrightTrace.Files, null);

        /// <summary>
        /// Like <see cref="SaveHtml"/>, choosing whether videos are embedded and how Playwright traces are carried. With
        /// <see cref="HtmlPlaywrightTrace.FromTraceZip"/>, <paramref name="traceZipName"/> is the file name of the trace
        /// zip saved next to the HTML. Returns every file written (the HTML first, then anything copied next to it).
        /// </summary>
        public IReadOnlyList<string> ExportHtml(string path, bool embedVideo, HtmlPlaywrightTrace playwright, string? traceZipName)
        {
            TraceMetadata meta;
            Dictionary<string, string> videos;
            lock (_gate)
            {
                _meta.Stopped = DateTimeOffset.UtcNow;
                meta = JsonSerializer.Deserialize<TraceMetadata>(JsonSerializer.Serialize(_meta, Json), Json)!;
                videos = new Dictionary<string, string>(_videoFiles);
            }
            return TraceHtmlExporter.Export(path, meta, Events, GetResource, videos, embedVideo, playwright, traceZipName);
        }

        /// <summary>Like <see cref="SaveHtml"/>, returning every file written (the HTML first, then any video copied next to it).</summary>
        public IReadOnlyList<string> ExportHtml(string path, bool embedVideo = true) => ExportHtml(path, embedVideo, true);

        sealed class CapturedFailure
        {
            // The event, not its seq: a child's events are renumbered when they join the parent.
            public CapturedFailure(TraceEvent ev, string? screenshotAfter, bool hasCapture) { Event = ev; ScreenshotAfter = screenshotAfter; HasCapture = hasCapture; }
            public TraceEvent Event { get; }
            public string? ScreenshotAfter { get; }
            public bool HasCapture { get; }
        }

        sealed class Scope : IDisposable
        {
            Action? _end;
            public Scope(Action end) { _end = end; }
            public void Dispose() { _end?.Invoke(); _end = null; }
        }
    }
}
