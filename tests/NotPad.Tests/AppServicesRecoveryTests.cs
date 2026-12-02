using Avalonia.Headless;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>Start-up recovery of recordings abandoned in <c>tmp/</c>.</summary>
/// <remarks>
/// Guards that a leftover jump clip (a disposable cut of an attachment the user already has) is deleted rather than
/// reported as a recovered recording, while a genuine abandoned recording beside it is still recovered.
/// </remarks>
public sealed class AppServicesRecoveryTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task InitializeAsync_JumpClip_IsDeletedNotRecoveredAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                Directory.CreateDirectory(environment.Paths.TempDirectory);
                var clip = Path.Combine(environment.Paths.TempDirectory, VideoJump.CLIP_PREFIX + "abc.mp4");
                var recording = Path.Combine(environment.Paths.TempDirectory, "abc.mp4");
                await File.WriteAllBytesAsync(clip, [1, 2, 3], CancellationToken.None);
                await File.WriteAllBytesAsync(recording, [1, 2, 3], CancellationToken.None);

                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                Assert.False(File.Exists(clip));
                Assert.False(File.Exists(recording));
                Assert.Equal(1, services.RecoveredRecordingCount);
                Assert.True(File.Exists(Path.Combine(services.RecoveredDirectory, "abc.mp4")));
            },
            CancellationToken.None);
}
