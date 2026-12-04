using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>The scheduled data move: pointer files in the default root, everything carried across on the next start.</summary>
public sealed class AppPathsMoveTests : IDisposable
{
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "nx-move-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Fact]
    public void Construct_PointerWithoutMove_UsesThePointedFolder()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var target = Path.Combine(_scratch, "elsewhere");
        Directory.CreateDirectory(defaultRoot);
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME), target);

        WithoutEnvironmentOverride(() =>
        {
            AppPaths paths = new(defaultRoot);
            Assert.Equal(Path.GetFullPath(target), paths.RootDirectory);
            Assert.Equal(defaultRoot, paths.DefaultRootDirectory);
        });
    }

    [Fact]
    public void Construct_ScheduledMove_CarriesEverythingAcrossAndForgetsTheSchedule()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var target = Path.Combine(_scratch, "moved");
        Directory.CreateDirectory(Path.Combine(defaultRoot, AppConstants.ATTACHMENTS_DIRECTORY_NAME));
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME), "db");
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.ATTACHMENTS_DIRECTORY_NAME, "a.png"), "png");

        WithoutEnvironmentOverride(() =>
        {
            AppPaths before = new(defaultRoot);
            before.ScheduleMove(target);

            AppPaths after = new(defaultRoot);

            Assert.Equal(Path.GetFullPath(target), after.RootDirectory);
            Assert.True(File.Exists(Path.Combine(target, AppConstants.DATABASE_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(target, AppConstants.ATTACHMENTS_DIRECTORY_NAME, "a.png")));
            Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME)));
            Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME)));
        });
    }

    [Fact]
    public void Construct_ScheduledMoveButTargetAlreadyHasData_LeavesBothFoldersAlone()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var target = Path.Combine(_scratch, "occupied");
        Directory.CreateDirectory(defaultRoot);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME), "old");
        File.WriteAllText(Path.Combine(target, AppConstants.DATABASE_FILE_NAME), "new");

        WithoutEnvironmentOverride(() =>
        {
            new AppPaths(defaultRoot).ScheduleMove(target);
            AppPaths after = new(defaultRoot);

            Assert.Equal("old", File.ReadAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME)));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, AppConstants.DATABASE_FILE_NAME)));
            Assert.Equal(Path.GetFullPath(target), after.RootDirectory);
        });
    }

    [Fact]
    public void Construct_ScheduledMoveFailsPartWay_KeepsEverythingInTheOldFolderAndPointsBackAtIt()
    {
        // Only Windows refuses to delete a file that is open; elsewhere nothing makes the move fail.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var defaultRoot = Path.Combine(_scratch, "default");
        var target = Path.Combine(_scratch, "moved");
        var attachments = Path.Combine(defaultRoot, AppConstants.ATTACHMENTS_DIRECTORY_NAME);
        Directory.CreateDirectory(attachments);
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME), "db");
        File.WriteAllText(Path.Combine(attachments, "a.png"), "a");
        File.WriteAllText(Path.Combine(attachments, "b.png"), "b");

        WithoutEnvironmentOverride(() =>
        {
            new AppPaths(defaultRoot).ScheduleMove(target);

            AppPaths after;
            using (new FileStream(Path.Combine(attachments, "a.png"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                after = new AppPaths(defaultRoot);
            }

            Assert.Equal(defaultRoot, after.RootDirectory);
            Assert.Equal("db", File.ReadAllText(after.DatabasePath));
            Assert.Equal("a", File.ReadAllText(Path.Combine(attachments, "a.png")));
            Assert.Equal("b", File.ReadAllText(Path.Combine(attachments, "b.png")));
            Assert.False(File.Exists(Path.Combine(target, AppConstants.DATABASE_FILE_NAME)));
            Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME)));
            Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME)));
            Assert.Equal(defaultRoot, new AppPaths(defaultRoot).RootDirectory);
        });
    }

    [Fact]
    public void Construct_ScheduledMoveFromAnOldNameFolder_CarriesTheDatabaseAcrossUnderTheCurrentName()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var source = Path.Combine(_scratch, "old");
        var target = Path.Combine(_scratch, "moved");
        Directory.CreateDirectory(defaultRoot);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, AppConstants.LEGACY_DATABASE_FILE_NAME), "db");
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME), source);
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME), target);

        WithoutEnvironmentOverride(() =>
        {
            AppPaths after = new(defaultRoot);

            Assert.Equal(Path.GetFullPath(target), after.RootDirectory);
            Assert.Equal("db", File.ReadAllText(after.DatabasePath));
            Assert.False(File.Exists(Path.Combine(source, AppConstants.LEGACY_DATABASE_FILE_NAME)));
        });
    }

    [Fact]
    public void ResolveCrashLogPath_ScheduledMovePending_FollowsThePointerAndMovesNothing()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var target = Path.Combine(_scratch, "moved");
        Directory.CreateDirectory(defaultRoot);
        File.WriteAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME), "db");

        WithoutEnvironmentOverride(() =>
        {
            new AppPaths(defaultRoot).ScheduleMove(target);

            var crashLogPath = AppPaths.ResolveCrashLogPath(defaultRoot);

            Assert.Equal(
                Path.Combine(Path.GetFullPath(target), AppConstants.LOGS_DIRECTORY_NAME, AppConstants.CRASH_LOG_FILE_NAME),
                crashLogPath);
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME)));
            Assert.False(Directory.Exists(target));
        });
    }

    [Fact]
    public void Construct_BlankOverrideBesideTheLegacyOverride_UsesTheLegacyOne()
    {
        var defaultRoot = Path.Combine(_scratch, "default");
        var legacyOverride = Path.Combine(_scratch, "legacy-override");
        var previous = Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE);
        var previousLegacy = Environment.GetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE);
        Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, "  ");
        Environment.SetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE, legacyOverride);

        try
        {
            Assert.Equal(Path.GetFullPath(legacyOverride), new AppPaths(defaultRoot).RootDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, previous);
            Environment.SetEnvironmentVariable(AppConstants.LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE, previousLegacy);
        }
    }

    [Fact]
    public void Construct_LegacyFolderBesideTheDefault_IsCarriedAcrossWithItsFilesRenamed()
    {
        var parent = Path.Combine(_scratch, "roaming");
        var legacyName = OperatingSystem.IsWindows() ? AppConstants.LEGACY_WINDOWS_DATA_FOLDER_NAME : AppConstants.LEGACY_UNIX_DATA_FOLDER_NAME;
        var newName = OperatingSystem.IsWindows() ? AppConstants.WINDOWS_DATA_FOLDER_NAME : AppConstants.UNIX_DATA_FOLDER_NAME;
        var legacy = Path.Combine(parent, legacyName);
        var defaultRoot = Path.Combine(parent, newName);

        Directory.CreateDirectory(Path.Combine(legacy, AppConstants.LOGS_DIRECTORY_NAME));
        Directory.CreateDirectory(Path.Combine(legacy, AppConstants.ATTACHMENTS_DIRECTORY_NAME));
        File.WriteAllText(Path.Combine(legacy, AppConstants.LEGACY_DATABASE_FILE_NAME), "db");
        File.WriteAllText(Path.Combine(legacy, AppConstants.LEGACY_DATA_MARKER_FILE_NAME), "marker");
        File.WriteAllText(Path.Combine(legacy, AppConstants.LOGS_DIRECTORY_NAME, AppConstants.LEGACY_LOG_FILE_NAME), "log");
        File.WriteAllText(Path.Combine(legacy, AppConstants.ATTACHMENTS_DIRECTORY_NAME, "a.png"), "png");

        WithoutEnvironmentOverride(() =>
        {
            AppPaths paths = new(defaultRoot);

            Assert.Equal(Path.GetFullPath(defaultRoot), paths.RootDirectory);
            Assert.False(Directory.Exists(legacy));
            Assert.Equal("db", File.ReadAllText(Path.Combine(defaultRoot, AppConstants.DATABASE_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_MARKER_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.LOGS_DIRECTORY_NAME, AppConstants.LOG_FILE_NAME)));
            Assert.True(File.Exists(Path.Combine(defaultRoot, AppConstants.ATTACHMENTS_DIRECTORY_NAME, "a.png")));
        });
    }

    private static void WithoutEnvironmentOverride(Action body)
    {
        var previous = Environment.GetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE);
        Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, null);
        try
        {
            body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE, previous);
        }
    }
}
