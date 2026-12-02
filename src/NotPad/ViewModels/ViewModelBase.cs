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
/// <para>
/// <b>Every command body in the application runs inside
/// <see cref="ExecuteGuardedAsync(Func{Task}, string)"/>.</b> An unhandled exception in an async
/// command is an unobserved task exception, which in a desktop app means the operation silently
/// did nothing and the user has no idea why. Routing all of them through one boundary means every
/// failure is logged with the operation that caused it and reported in the user's own terms, and
/// the application is still running afterwards.
/// </para>
/// <para>
/// The bare <c>catch (Exception)</c> here is one of the few the conventions permit: this is a
/// last-resort boundary, it names what it did with the exception, and the alternative is a
/// process that dies while the user is holding a bug report they have not finished writing.
/// </para>
/// </remarks>
internal abstract class ViewModelBase(IDialogService dialogs, ILogSink log) : ObservableObject
{
    private const string GENERIC_ERROR_TITLE = "Something went wrong";

    protected IDialogService Dialogs => dialogs;

    protected ILogSink Log => log;

    /// <summary>The concrete ViewModel's type name, used as the log-message prefix.</summary>
    /// <remarks>
    /// Every guarded command failure in the application used to log under the literal prefix
    /// "ViewModel", so ten different screens produced indistinguishable lines and the log could not
    /// say which one failed — <c>AttachmentsPanelViewModel.DeleteAttachmentAsync</c> and
    /// <c>MainWindowViewModel.DeleteNoteAsync</c> in particular read almost identically. The
    /// operation name alone names the method, never the type.
    /// </remarks>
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
            // Cancellation is the caller changing their mind — a shutdown, a closed window. It is
            // an outcome, not a failure, and telling the user about it would be noise.
            log.Info($"{LogPrefix} - Operation cancelled. Operation={operationName}");
        }
        catch (Exception exception)
        {
            log.Error($"{LogPrefix} - Operation failed. Operation={operationName}", exception);
            await ReportFailureAsync(Describe(exception), exception.ToString());
        }
    }

    /// <summary>How a guarded failure reaches the user. Overridden where a modal would land behind their work.</summary>
    /// <remarks>
    /// <para>
    /// A modal error dialog is the right answer for a command the user just clicked. It is the wrong
    /// answer for one a system-wide hotkey started while they were in another application: the
    /// dialog is owned by a minimised window, it takes focus from whatever they were capturing, and
    /// it has to be dismissed before anything else can happen.
    /// </para>
    /// <para>
    /// Only <c>AttachmentsPanelViewModel</c> can run a command with the shell out of sight, so it is
    /// the only override. The log line above is unchanged on every path, which is the point of
    /// extracting the report rather than the whole catch.
    /// </para>
    /// </remarks>
    protected virtual Task ReportFailureAsync(string message, string details) =>
        dialogs.ShowErrorAsync(GENERIC_ERROR_TITLE, message, details);

    /// <summary>Turns an exception into something worth reading, by the kind of failure it is.</summary>
    /// <remarks>
    /// <para>
    /// Every branch here corresponds to a row in the plan's failure-modes table. The default is
    /// the exception's own message rather than a generic sentence, because for the failures that
    /// were not anticipated the raw text is the only information anyone has.
    /// </para>
    /// </remarks>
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
