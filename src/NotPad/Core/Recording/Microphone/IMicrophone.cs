namespace NotPad.Core.Recording.Microphone;

/// <summary>The computer's microphone, as the video editor records a voice-over from it.</summary>
internal interface IMicrophone
{
    /// <summary>Starts recording into a WAV file at <paramref name="wavPath"/>, once the microphone is heard to be live.</summary>
    /// <exception cref="MicrophoneUnavailableException">There is no microphone, or it cannot be opened; the message says so in plain words.</exception>
    public Task<IMicrophoneTake> StartAsync(string wavPath, CancellationToken cancellationToken);
}

/// <summary>One take being recorded from the microphone.</summary>
internal interface IMicrophoneTake : IDisposable
{
    /// <summary>How loud the microphone has been since this was last read, 0 (silence) to 1 (as loud as it goes).</summary>
    public double TakeLevel();

    /// <summary>Stops recording and finishes the file; returns how long the take is, in milliseconds.</summary>
    public Task<long> StopAsync();
}

/// <summary>There is no microphone to record from, or it could not be opened.</summary>
internal sealed class MicrophoneUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>What the editor says when no microphone is there at all.</summary>
    internal const string NO_MICROPHONE_MESSAGE =
        "No microphone was found. Plug one in (or turn it on in your sound settings), then press Record voice again.";

    /// <summary>What it says when there is one, but it would not start.</summary>
    internal const string NOT_OPENED_MESSAGE =
        "The microphone could not be opened. Another program may be using it, or NotPad may not be allowed to use it in your privacy settings.";
}
