namespace NotPad.Core;

/// <summary>A sink that discards everything. For tests and for the pre-initialisation window.</summary>
/// <remarks>
/// <para>
/// The empty bodies here are the one place in the codebase where doing nothing is the whole
/// point, so they are not the banned "swallowed exception" pattern: nothing is being caught and
/// nothing is being hidden. A test that asserts on log output would use its own recording sink
/// instead.
/// </para>
/// </remarks>
internal sealed class NullLogSink : ILogSink
{
    internal static readonly NullLogSink Instance = new();

    public void Info(string message)
    {
    }

    public void Warn(string message)
    {
    }

    public void Error(string message, Exception? exception = null)
    {
    }
}
