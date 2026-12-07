using System.Diagnostics;
using Xunit;

namespace NotPad.Tests;

/// <summary>Polls for something that happens asynchronously, and fails the test when it never does.</summary>
/// <remarks>
/// Failing on timeout matters: a wait that just gives up lets the assertions after it run against a state that never
/// settled, so a test passes or fails for the wrong reason.
/// </remarks>
internal static class TestWait
{
    private const int DEFAULT_TIMEOUT_MS = 5_000;
    private const int STEP_MS = 10;

    /// <summary>Waits until <paramref name="condition"/> holds; fails with <paramref name="what"/> after the timeout.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what = "the condition", int timeoutMs = DEFAULT_TIMEOUT_MS)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.ElapsedMilliseconds < timeoutMs, $"Timed out after {timeoutMs} ms waiting for {what}.");
            await Task.Delay(STEP_MS);
        }
    }
}
