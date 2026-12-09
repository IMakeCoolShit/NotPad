using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Save this frame: the picture at the playhead, kept as a PNG image beside the recording, with a passing word over
/// the picture to say it was. The edit is not touched, and the editor stays open.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string FRAME_SAVED_FORMAT = "Saved this frame as “{0}” beside the recording.";
    private const string FRAME_NAME_FORMAT = "{0} – frame at {1}";
    private const string SAVE_FRAME_TIP = "Save the picture at the playhead as an image beside the recording";
    private const string SAVING_FRAME_TIP = "Saving the picture…";
    private const string FRAME_NOT_OPEN_TIP = "Works once the recording has opened";

    /// <summary>How long the word that a frame was saved stays on screen.</summary>
    internal static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(4);

    private CancellationTokenSource? _toastCancellation;

    /// <summary>True while a frame is being saved, so a second press waits for the first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveFrame), nameof(SaveFrameToolTip))]
    [NotifyCanExecuteChangedFor(nameof(SaveFrameCommand))]
    public partial bool IsSavingFrame { get; private set; }

    /// <summary>A passing word over the picture (a frame saved), or empty; it goes by itself after a few seconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    public partial string ToastText { get; private set; } = string.Empty;

    public bool HasToast => ToastText.Length > 0;

    public bool CanSaveFrame => HasRecording && !IsSaving && !IsSavingFrame;

    public string SaveFrameToolTip => IsSavingFrame ? SAVING_FRAME_TIP : HasRecording ? SAVE_FRAME_TIP : FRAME_NOT_OPEN_TIP;

    /// <summary>"meeting – frame at 0:12.3": the saved picture's name, from the recording's and the moment.</summary>
    internal static string FrameName(string sourceDisplayName, long positionMs)
    {
        var name = sourceDisplayName.Trim();
        var extension = Path.GetExtension(name);
        if (extension.Equals(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase)
            || extension.Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^extension.Length];
        }

        return string.Format(CultureInfo.CurrentCulture, FRAME_NAME_FORMAT, name, DurationConverter.FormatTenths(positionMs));
    }

    /// <summary>Saves the picture at the playhead as a PNG beside the recording, then says so.</summary>
    /// <remarks>
    /// The picture is the source's own at full size: an MP4 is grabbed as a PNG; a .nxrec frame (a JPEG) is decoded
    /// and written as a PNG, so the image is one kind whatever it came from. A failure is said in the banner.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanSaveFrame))]
    private Task SaveFrameAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_frames is not { } frames || !CanSaveFrame)
            {
                return;
            }

            Pause();
            var positionMs = Math.Clamp((long)PositionMs, 0, Math.Max(0, frames.DurationMs - 1));
            IsSavingFrame = true;
            ErrorText = string.Empty;
            try
            {
                var token = _lifetime.Token;
                var still = await Task.Run(() => frames.GetStillAsync(positionMs, token), token);
                var png = ImageProbe.Probe(still).Format == ProbedImageFormat.Png ? still : await Task.Run(() => ToPng(still), token);
                var saved = await _edits.SaveFrameAsync(_noteId, FrameName(_source.DisplayName, positionMs), png, token);
                await _onSaved(saved);
                ShowToast(string.Format(CultureInfo.CurrentCulture, FRAME_SAVED_FORMAT, saved.DisplayName));
            }
            catch (OperationCanceledException)
            {
                // The editor closed while the picture was being saved.
            }
            catch (Exception exception) when (exception is RecordingEditException or ImageDecodeException)
            {
                ErrorText = exception.Message;
            }
            finally
            {
                IsSavingFrame = false;
            }
        },
        nameof(SaveFrameAsync));

    [RelayCommand]
    private void DismissToast() => ToastText = string.Empty;

    private byte[] ToPng(byte[] encoded)
    {
        using var decoded = _codec.Decode(encoded);
        return _codec.EncodePng(decoded.Bgra.AsSpan(0, decoded.PixelByteLength), decoded.Width, decoded.Height, decoded.Stride, maxLongEdge: 0);
    }

    /// <summary>Shows <paramref name="text"/> over the picture, until <see cref="ToastDuration"/> has passed or another replaces it.</summary>
    internal void ShowToast(string text)
    {
        _toastCancellation?.Cancel();
        _toastCancellation?.Dispose();
        CancellationTokenSource hiding = new();
        _toastCancellation = hiding;
        ToastText = text;
        _ = HideToastLaterAsync(text, hiding.Token);
    }

    private async Task HideToastLaterAsync(string text, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(ToastDuration, _time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_disposed && ToastText == text)
        {
            ToastText = string.Empty;
        }
    }
}
