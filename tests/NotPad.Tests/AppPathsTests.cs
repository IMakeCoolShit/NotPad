using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins where the application's data actually lives, and the atomic-rename precondition.</summary>
/// <remarks>
/// <para>
/// Two classes of bug. The first is a data folder that moves between releases, which silently
/// orphans every note a user has ever written. The second is subtler and is what
/// <c>TempDirectory_IsInsideRootDirectory</c> guards: every attachment write stages into
/// <c>tmp/</c> and then calls <c>File.Move</c> onto its final path. That move is an atomic
/// rename only while both paths are on the same volume. Move <c>tmp/</c> to the system temp
/// folder — an entirely reasonable-looking refactor — and the move silently degrades to a
/// copy-then-delete, which is interruptible, which reintroduces the half-written attachment the
/// staging design exists to prevent.
/// </para>
/// </remarks>
public sealed class AppPathsTests : IDisposable
{
    private readonly TestEnvironment _environment = new();

    public void Dispose() => _environment.Dispose();

    [Fact]
    public void RootDirectory_EnvironmentOverrideIsSet_OverrideWins()
    {
        AppPaths paths = new();

        Assert.Equal(Path.GetFullPath(_environment.RootDirectory), paths.RootDirectory);
    }

    [Fact]
    public void RootDirectory_NoOverride_UsesThePlatformConvention()
    {
        var previous = Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE);
        Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, null);

        try
        {
            // The resolver, not an instance: constructing AppPaths against the real default root
            // would run the legacy carry-over on the developer's own data folder.
            var root = AppPaths.ResolveDefaultRootDirectory();

            if (OperatingSystem.IsWindows())
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
                Assert.Equal(Path.Combine(appData, AppConstants.WINDOWS_DATA_FOLDER_NAME), root);
            }
            else
            {
                Assert.EndsWith(AppConstants.UNIX_DATA_FOLDER_NAME, root, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, previous);
        }
    }

    [Theory]
    [InlineData("data")]
    [InlineData("./share")]
    [InlineData("  ")]
    [InlineData(null)]
    public void ValidXdgDataHome_RelativeOrBlank_IsIgnored(string? value)
    {
        Assert.Null(AppPaths.ValidXdgDataHome(value));
    }

    [Fact]
    public void ValidXdgDataHome_Absolute_IsUsed()
    {
        var absolute = Path.Combine(Path.GetTempPath(), "xdg-data");

        Assert.Equal(absolute, AppPaths.ValidXdgDataHome(" " + absolute + " "));
    }

    [Fact]
    public void EveryPath_IsInsideRootDirectory()
    {
        var paths = _environment.Paths;
        var root = paths.RootDirectory + Path.DirectorySeparatorChar;

        Assert.StartsWith(root, paths.DatabasePath, StringComparison.Ordinal);
        Assert.StartsWith(root, paths.AttachmentsDirectory, StringComparison.Ordinal);
        Assert.StartsWith(root, paths.ThumbnailsDirectory, StringComparison.Ordinal);
        Assert.StartsWith(root, paths.TempDirectory, StringComparison.Ordinal);
        Assert.StartsWith(root, paths.LogFilePath, StringComparison.Ordinal);
        Assert.StartsWith(root, paths.CrashLogPath, StringComparison.Ordinal);
    }

    [Fact]
    public void TempDirectory_IsInsideRootDirectory_SoStagingMovesStayOnOneVolume()
    {
        var paths = _environment.Paths;

        Assert.Equal(
            Path.GetPathRoot(paths.AttachmentsDirectory),
            Path.GetPathRoot(paths.TempDirectory));

        Assert.Equal(paths.RootDirectory, Path.GetDirectoryName(paths.TempDirectory));
    }

    [Fact]
    public void EnsureCreated_RunTwice_IsIdempotent()
    {
        var paths = _environment.Paths;

        paths.EnsureCreated();
        paths.EnsureCreated();

        Assert.True(Directory.Exists(paths.RootDirectory));
        Assert.True(Directory.Exists(paths.AttachmentsDirectory));
        Assert.True(Directory.Exists(paths.ThumbnailsDirectory));
        Assert.True(Directory.Exists(paths.TempDirectory));
        Assert.True(Directory.Exists(Path.GetDirectoryName(paths.LogFilePath)));
    }

    [Fact]
    public void LogFilePath_AndCrashLogPath_ShareTheLogsFolderAndAreDistinct()
    {
        var paths = _environment.Paths;

        Assert.Equal(Path.GetDirectoryName(paths.LogFilePath), Path.GetDirectoryName(paths.CrashLogPath));
        Assert.NotEqual(paths.LogFilePath, paths.CrashLogPath);
    }
}
