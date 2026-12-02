namespace NotPad.Core;

/// <summary>The whole logging surface of the application.</summary>
/// <remarks>
/// <para>
/// <b>Why not <c>ILogger&lt;T&gt;</c>.</b> The house style is Microsoft.Extensions.Logging, and
/// that is the right answer in a service. Here it would mean adding a package, a provider and a
/// factory to a self-contained desktop binary purely to append lines to one file that only ever
/// gets read when something has already gone wrong. Three methods and a lock cover every call
/// site in the app, so that is what this is.
/// </para>
/// <para>
/// <b>Messages keep the house shape</b> — <c>"TypeName - Key=Value Key=Value"</c>, ids first.
/// Because the sink takes a formatted string rather than a template plus arguments, messages
/// are interpolated at the call site; there is no structured backend for the placeholders to
/// survive into.
/// </para>
/// <para>
/// <b>Never log note content or file contents.</b> Paths, sizes, counts, exception types and
/// exception messages only. A note is the user's bug report and a screenshot filename is not
/// worth leaking their prose into a plaintext file.
/// </para>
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
