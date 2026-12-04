using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>The parts of the status strip that do not belong to a document.</summary>
/// <remarks>
/// Per-document readouts (caret, length, language, encoding) bind straight to <see cref="NoteTabViewModel"/>; this
/// holds only the global ones: the recording readout and one-line messages.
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
    /// <remarks>For answers to something the user just did, which are not failures and need no dialog.</remarks>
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
