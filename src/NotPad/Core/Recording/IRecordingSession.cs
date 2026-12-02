namespace NotPad.Core.Recording;

/// <summary>A running recording, whichever engine is behind it.</summary>
/// <remarks>
/// Two engines exist: the in-process frame loop that writes <c>.nxrec</c>, and ffmpeg driving
/// the platform's own screen grabber straight into an MP4. The panel talks to this and never
/// learns which one it got.
/// </remarks>
internal interface IRecordingSession : IAsyncDisposable
{
    /// <summary>Raised once, from a worker thread, when the engine stops on its own with an error.</summary>
    public event EventHandler<string>? Failed;

    public bool IsRunning { get; }

    public int Width { get; }

    public int Height { get; }

    public RecordingStats ReadStats();

    public Task<RecordingResult> StopAsync();

    public Task AbortAsync();
}
