using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>The parts of the status strip that do not belong to a document.</summary>
/// <remarks>
/// <para>
/// Caret position, length, language, encoding and last-save time all live on
/// <see cref="NoteTabViewModel"/> and are bound straight through, because they are properties of
/// the tab and pushing them here would create a second, slightly stale opinion about what the
/// buffer contains. What is left is genuinely global: the recording indicator and the one-line
/// messages that answer something the user just did.
/// </para>
/// <para>
/// Derives from <c>ObservableObject</c> rather than <see cref="ViewModelBase"/> because it has no
/// commands and therefore nothing that can fail.
/// </para>
/// </remarks>
internal sealed partial class StatusBarViewModel : ObservableObject, IDisposable
{
    /// <summary>How long a transient message stays before the strip goes quiet again.</summary>
    private const int TRANSIENT_MESSAGE_SECONDS = 6;

    private readonly DispatcherTimer _transientTimer;
    private bool _disposed;

    public StatusBarViewModel()
    {
        _transientTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(TRANSIENT_MESSAGE_SECONDS) };
        _transientTimer.Tick += OnTransientExpired;
    }

    /// <summary>A message, an answer or a warning. Empty most of the time.</summary>
    [ObservableProperty]
    public partial string WarningText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    public partial string RecordingText { get; set; } = string.Empty;

    public bool HasMessage => !string.IsNullOrEmpty(WarningText);

    /// <summary>Says something once and takes it back after a few seconds.</summary>
    /// <remarks>
    /// <para>
    /// This is where "there is no image on the clipboard" and "the recording was too short" go.
    /// Both are answers to something the user just did, not failures, and a modal dialog for them
    /// would be an interruption that has to be dismissed before work continues.
    /// </para>
    /// </remarks>
    public void ShowTransientMessage(string message)
    {
        if (_disposed)
        {
            return;
        }

        WarningText = message;
        _transientTimer.Stop();
        _transientTimer.Start();
    }

    /// <summary>A message that stays until it is replaced — the recording soft-warning.</summary>
    /// <remarks>
    /// Guarded against a disposed instance for the same reason as
    /// <see cref="ShowTransientMessage"/>: a recording worker that fails during shutdown posts here
    /// through the dispatcher, and by then the shell has already disposed this object.
    /// </remarks>
    public void ShowStickyMessage(string message)
    {
        if (_disposed)
        {
            return;
        }

        _transientTimer.Stop();
        WarningText = message;
    }

    public void ClearMessage()
    {
        if (_disposed)
        {
            return;
        }

        _transientTimer.Stop();
        WarningText = string.Empty;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _transientTimer.Stop();
        _transientTimer.Tick -= OnTransientExpired;
    }

    partial void OnWarningTextChanged(string value) => OnPropertyChanged(nameof(HasMessage));

    private void OnTransientExpired(object? sender, EventArgs e)
    {
        _transientTimer.Stop();
        WarningText = string.Empty;
    }
}
