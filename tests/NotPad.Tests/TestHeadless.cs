using Avalonia.Headless;

namespace NotPad.Tests;

/// <summary>The one headless Avalonia session of the test process.</summary>
/// <remarks>
/// Avalonia's application can be set up once per process, so every test class that needs the UI
/// thread, a window or a <c>DispatcherTimer</c> shares this session instead of starting its own.
/// </remarks>
internal static class TestHeadless
{
    public static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(HeadlessShellApp)));
}
