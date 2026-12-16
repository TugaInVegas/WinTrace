using System;

namespace WinTrace
{
    /// <summary>A step failure reported as text (see <see cref="TraceRecorder.TraceStep.Fail(string)"/>).</summary>
    public sealed class StepFailedException : Exception
    {
        public StepFailedException(string message) : base(message) { }
    }
}
