namespace NotPad.Core;

/// <summary>The whole logging surface of the application.</summary>
/// <remarks>
/// A three-method sink instead of <c>ILogger&lt;T&gt;</c>, to keep logging dependency-free in a desktop binary.
/// Messages use the shape <c>"TypeName - Key=Value Key=Value"</c>, interpolated at the call site. Never log note or
/// file contents: paths, sizes, counts and exception types only.
/// </remarks>
internal interface ILogSink
{
    /// <summary>A decision made or a state changed.</summary>
    public void Info(string message);

    /// <summary>A skipped or no-op path that a reader might have expected to do something.</summary>
    public void Warn(string message);

    /// <summary>A failure that was absorbed. State what happens next in the message.</summary>
    public void Error(string message, Exception? exception = null);
}
