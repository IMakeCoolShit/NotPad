using System.Diagnostics;
using System.Runtime.InteropServices;
using NotPad.Core;
using NotPad.Core.Recording.Windows;
using Xunit;

namespace NotPad.Tests;

/// <summary>The Windows system-audio pipe, torn down before ffmpeg ever connects.</summary>
/// <remarks>Needs a real render device, so it returns early off Windows or on a machine without one.</remarks>
public sealed class WasapiLoopbackSourceTests
{
    /// <summary>Well under the source's 2 s join timeout, which is what a stuck connect thread costs.</summary>
    private const int PROMPT_DISPOSE_MS = 1_000;

    [Fact]
    public void Dispose_FfmpegNeverConnected_ReleasesTheConnectThreadPromptly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WasapiLoopbackSource source;
        try
        {
            source = WasapiLoopbackSource.Start(NullLogSink.Instance);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or NAudio.MmException)
        {
            // No audio endpoint on this machine (a CI runner); there is nothing to tear down.
            return;
        }

        var clock = Stopwatch.StartNew();
        source.Dispose();

        Assert.True(
            clock.ElapsedMilliseconds < PROMPT_DISPOSE_MS,
            $"Dispose took {clock.ElapsedMilliseconds} ms, so the connect thread stayed blocked on the pipe");
    }
}
