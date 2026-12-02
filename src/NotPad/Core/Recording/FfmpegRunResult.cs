namespace NotPad.Core.Recording;

/// <summary>How one ffmpeg run ended. Every outcome is a value; only failing to start throws.</summary>
internal sealed record FfmpegRunResult(int ExitCode, bool TimedOut, bool Cancelled, string StderrTail, TimeSpan Elapsed)
{
    public bool Succeeded => !TimedOut && !Cancelled && ExitCode == 0;
}
