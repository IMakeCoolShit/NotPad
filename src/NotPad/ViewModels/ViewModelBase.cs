using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Data;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The base every ViewModel derives from, and the one place a command can fail.</summary>
/// <remarks>
/// Every command body runs inside <see cref="ExecuteGuardedAsync(Func{Task}, string)"/>, so an exception in an async
/// command is logged with its operation and reported to the user instead of vanishing as an unobserved task
/// exception. Its bare <c>catch (Exception)</c> is a deliberate last-resort boundary.
/// </remarks>
internal abstract class ViewModelBase(IDialogService dialogs, ILogSink log) : ObservableObject
{
    private const string GENERIC_ERROR_TITLE = "Something went wrong";

    private IDialogService _dialogs = dialogs;

    protected IDialogService Dialogs => _dialogs;

    protected ILogSink Log => log;

    /// <summary>The concrete ViewModel's type name, used as the log-message prefix.</summary>
    private string LogPrefix => GetType().Name;

    /// <summary>Runs a command body, turning any failure into a log line and an error dialog.</summary>
    protected async Task ExecuteGuardedAsync(Func<Task> action, string operationName)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Cancellation (a shutdown, a closed window) is an outcome, not a failure.
            log.Info($"{LogPrefix} - Operation cancelled. Operation={operationName}");
        }
        catch (Exception exception)
        {
            log.Error($"{LogPrefix} - Operation failed. Operation={operationName}", exception);
            await ReportFailureAsync(Describe(exception), exception.ToString());
        }
    }

    /// <summary>How a guarded failure reaches the user. Overridden where a modal would land behind their work.</summary>
    /// <remarks>The failure has already been logged; an override changes only how the user is told.</remarks>
    protected virtual Task ReportFailureAsync(string message, string details) =>
        _dialogs.ShowErrorAsync(GENERIC_ERROR_TITLE, message, details);

    /// <summary>
    /// From now on this ViewModel's questions and errors open over the window showing it, not over the shell: for a
    /// side window that may be on another monitor or in front of the shell.
    /// </summary>
    protected void OwnDialogsByOwnWindow() => _dialogs = _dialogs.OwnedBy(this);

    /// <summary>Turns an exception into something worth reading, by the kind of failure it is.</summary>
    /// <remarks>Unanticipated failures fall back to the exception's own message, the only information there is.</remarks>
    protected static string Describe(Exception exception) => exception switch
    {
        DataStoreException dataStore => dataStore.Message,
        ScreenCaptureUnsupportedException unsupported => unsupported.Message,
        ScreenCaptureException capture => $"The screen could not be captured. {capture.Message}",
        RecordingFormatException format => $"That recording could not be read. {format.Message}",
        ImageDecodeException decode => $"That image could not be read. {decode.Message}",
        UnauthorizedAccessException denied => $"Access was denied. {denied.Message}",
        FileNotFoundException missing => $"That file no longer exists. {missing.Message}",
        DirectoryNotFoundException missingFolder => $"That folder no longer exists. {missingFolder.Message}",
        IOException io when DataStoreException.IsDiskFull(io) => "There is not enough free disk space to complete that.",
        IOException io => $"A file could not be read or written. {io.Message}",
        InvalidOperationException invalid => invalid.Message,
        _ => exception.Message
    };
}
