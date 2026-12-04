using System.Globalization;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Views;
using NotPad.Views.Dialogs;

namespace NotPad;

public partial class App
{
    /// <summary>Suffix for a database moved aside after the user chose to start fresh.</summary>
    private const string CORRUPT_DATABASE_SUFFIX_FORMAT = ".corrupt-yyyyMMdd-HHmmss";

    /// <summary>The SQLite side files that must travel with the database when it is moved.</summary>
    private static readonly string[] _databaseSideCarSuffixes = ["-wal", "-shm"];

    /// <summary>Migrates and reconciles the data folder, offering recovery for a corrupt database.</summary>
    /// <remarks>
    /// A corrupt database is moved aside, never deleted, together with its WAL and shared-memory files so a stale WAL
    /// is not replayed into the fresh one. The startup sweep refuses to run on an empty keep-set while attachment files
    /// exist, so the user's screenshots survive the recovery.
    /// </remarks>
    private static async Task InitializeStoreAsync(AppServices services)
    {
        try
        {
            await Task.Run(() => services.InitializeAsync());
            return;
        }
        catch (DataStoreException dataStore) when (dataStore.Failure == DataStoreFailure.Corrupt)
        {
            services.Log.Error("App - The database could not be opened and appears to be corrupt.", dataStore);

            var startFresh = await services.Dialogs.ConfirmAsync(
                "The notes database cannot be read",
                $"{dataStore.Message}{Environment.NewLine}{Environment.NewLine}"
                + $"{services.Paths.DatabasePath}{Environment.NewLine}{Environment.NewLine}"
                + "It can be moved aside and a new, empty one created. The file is kept, not deleted, "
                + "and your screenshots and recordings in the attachments folder are left untouched.",
                "Start fresh",
                "Quit",
                destructive: false);

            if (!startFresh)
            {
                throw;
            }

            MoveDatabaseAside(services);
        }

        // A second failure has no recovery left to offer and surfaces as the startup error dialog.
        await Task.Run(() => services.InitializeAsync());

        services.Log.Warn(
            $"App - Started with a fresh database after the previous one was moved aside. CreatedThisRun={services.Migrator.CreatedDatabaseThisRun}");

        await services.Dialogs.ShowErrorAsync(
            "A new database was created",
            $"The unreadable database was renamed and left in {services.Paths.RootDirectory}. "
            + "Your notes are not in the new one, but your attachment files were not touched.");
    }

    private static void MoveDatabaseAside(AppServices services)
    {
        var suffix = DateTime.Now.ToString(CORRUPT_DATABASE_SUFFIX_FORMAT, CultureInfo.InvariantCulture);
        var databasePath = services.Paths.DatabasePath;

        File.Move(databasePath, databasePath + suffix);
        services.Log.Warn($"App - The corrupt database was moved aside. Suffix={suffix}");

        foreach (var sideCar in _databaseSideCarSuffixes)
        {
            var sideCarPath = databasePath + sideCar;

            try
            {
                if (File.Exists(sideCarPath))
                {
                    File.Move(sideCarPath, sideCarPath + suffix);
                }
            }
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
            {
                // A side file that will not move is not fatal on its own — SQLite recreates both —
                // but a stale one left beside a fresh database could be replayed into it, so the
                // user is told rather than left with a silent risk.
                services.Log.Error($"App - A database side file could not be moved aside. Suffix={sideCar}", exception);
            }
        }
    }

    /// <summary>Reports a start that could not be completed. Never throws, whatever happens.</summary>
    private async Task ShowStartupFailureAsync(MainWindow window, AppServices? services, Exception exception)
    {
        var dataFolder = services?.Paths.RootDirectory ?? "(the data folder could not be resolved)";

        var message = exception is DataStoreException dataStore
            ? dataStore.Message
            : $"{AppConstants.APP_NAME} could not start. {exception.Message}";

        try
        {
            ErrorDialog dialog = new(
                $"{AppConstants.APP_NAME} could not start",
                $"{message}{Environment.NewLine}{Environment.NewLine}Data folder: {dataFolder}",
                exception.ToString());

            await dialog.ShowDialog(window);
        }
        catch (Exception dialogFailure)
        {
            // Anything at all: the shell window may not be in a state that can own a modal, or the
            // dialog's own construction may fail on a platform with no font stack. This method is
            // awaited from inside a catch block that nothing encloses, so a throw here becomes an
            // unobserved task exception and the user gets an empty window that never fills in.
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: {message}");
            Console.Error.WriteLine(dialogFailure.ToString());
            services?.Log.Error("App - The startup failure could not be shown.", dialogFailure);
        }
        finally
        {
            try
            {
                window.Close();
            }
            catch (Exception closeFailure)
            {
                services?.Log.Error("App - The shell window could not be closed after a failed start.", closeFailure);
            }
        }
    }
}
