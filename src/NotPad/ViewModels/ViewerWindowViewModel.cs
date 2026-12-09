using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;
using NotPad.Views.Controls.Annotations;

namespace NotPad.ViewModels;

/// <summary>The viewer window: an image or a player, plus navigation across a note's attachments.</summary>
/// <remarks>
/// <para>
/// A separate, reused window (not a pane) so it can sit on another monitor while the user types. This ViewModel owns
/// the reader, decode task and frame cache, and drops them when the window closes.
/// </para>
/// <para>
/// At most one of <see cref="ImageViewer"/> and <see cref="Player"/> is non-null; switching disposes the old one
/// first, so two decoded recordings are never resident. Content is detached from the bindings before it is
/// disposed, because disposing a bound bitmap crashes the next render.
/// </para>
/// <para>
/// Images are decoded through <see cref="IImageCodec"/>, not Avalonia, so a pixel ceiling guards against a tiny
/// file that declares a huge image, and bitmaps are built on the UI thread.
/// </para>
/// </remarks>
internal sealed partial class ViewerWindowViewModel(
    IAttachmentFileStore fileStore,
    IImageCodec codec,
    IAttachmentService attachmentService,
    IThumbnailService thumbnails,
    Func<Attachment, Task> onAttachmentEdited,
    Func<Attachment, Task>? editRecording,
    Func<Attachment, ReadOnlyMemory<byte>, Task> onMarksSaved,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log), IDisposable
{
    private const string TEXT_PROMPT_TITLE = "Add a label";
    private const string TEXT_PROMPT_MESSAGE = "Text to put on the picture";
    private const string REVERT_TITLE = "Revert to original?";
    private const string REVERT_MESSAGE = "Every mark saved onto this screenshot will be removed and the untouched capture put back.";
    private const string REVERT_CONFIRM = "Revert";

    private readonly List<Attachment> _attachments = [];
    private int _index = -1;
    private bool _disposed;

    /// <summary>
    /// Bumped by every load. A load that finishes after a newer one started disposes what it opened instead of
    /// replacing the newer content.
    /// </summary>
    private int _loadGeneration;

    [ObservableProperty]
    public partial string Title { get; set; } = AppConstants.APP_NAME;

    [ObservableProperty]
    public partial ImageViewerViewModel? ImageViewer { get; set; }

    [ObservableProperty]
    public partial RecordingPlayerViewModel? Player { get; set; }

    /// <summary>Shown instead of the content when the attachment could not be opened at all.</summary>
    [ObservableProperty]
    public partial string? FailureText { get; set; }

    [ObservableProperty]
    public partial bool CanGoPrevious { get; set; }

    [ObservableProperty]
    public partial bool CanGoNext { get; set; }

    [ObservableProperty]
    public partial string PositionText { get; set; } = string.Empty;

    public bool IsImage => ImageViewer != null;

    public bool IsRecording => Player != null;

    /// <summary>True when a recording is shown and the shell gave this viewer a way to open the editor.</summary>
    public bool CanEditRecording => IsRecording && editRecording != null;

    public bool HasFailure => FailureText != null;

    /// <summary>Points the viewer at one attachment out of a note's set. Safe to call repeatedly.</summary>
    /// <summary>A tool is in hand on the current picture, so the window's keys belong to it.</summary>
    public bool IsAnnotating => ImageViewer is { IsAnnotating: true };

    public async Task ShowAsync(
        IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null)
    {
        // Generic files (an MP4, a PDF) open in the operating system, so next/previous steps over them.
        _attachments.Clear();
        _attachments.AddRange(attachments.Where(attachment => attachment.Kind != AttachmentKind.File || attachment.Id == selectedId));

        _index = 0;
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].Id == selectedId)
            {
                _index = i;
                break;
            }
        }

        await LoadCurrentAsync();

        if (startAnnotating && ImageViewer is { CanEdit: true } viewer)
        {
            viewer.ActiveTool = AnnotationTool.Arrow;
        }

        if (startPositionMs is { } ms && Player != null)
        {
            Player.SeekTo(ms);
        }
    }

    /// <summary>Drops an attachment that has been deleted while this window was showing its note.</summary>
    /// <remarks>
    /// Without this the viewer goes on counting it in the "N of M" readout, keeps it reachable with
    /// the arrow keys, and — for an image — keeps rendering it from a bitmap whose file has already
    /// been removed. When it is the one on screen the viewer moves to a neighbour, because leaving
    /// a deleted item displayed contradicts what the user was just told happened.
    /// </remarks>
    public async Task RemoveAttachmentAsync(Guid attachmentId)
    {
        var removedIndex = -1;
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].Id == attachmentId)
            {
                removedIndex = i;
                break;
            }
        }

        if (removedIndex < 0)
        {
            return;
        }

        _attachments.RemoveAt(removedIndex);

        if (removedIndex != _index)
        {
            if (removedIndex < _index)
            {
                _index--;
            }

            PositionText = string.Create(CultureInfo.InvariantCulture, $"{_index + 1} of {_attachments.Count}");
            UpdateNavigation();
            return;
        }

        // The one on screen went away. Clamp onto a neighbour, or empty the window when it was the
        // last attachment the note had.
        _index = Math.Min(_index, _attachments.Count - 1);
        await LoadCurrentAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearContent();
    }

    partial void OnImageViewerChanged(ImageViewerViewModel? value)
    {
        OnPropertyChanged(nameof(IsImage));
        OnPropertyChanged(nameof(IsAnnotating));
    }

    partial void OnPlayerChanged(RecordingPlayerViewModel? value)
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(CanEditRecording));
    }

    partial void OnFailureTextChanged(string? value) => OnPropertyChanged(nameof(HasFailure));

    /// <summary>Opens the shown recording in the editor; the viewer stays as it is.</summary>
    [RelayCommand]
    private Task EditCurrentRecordingAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (editRecording is not { } edit || !IsRecording || _index < 0 || _index >= _attachments.Count)
            {
                return;
            }

            Player?.Pause();

            await edit(_attachments[_index]);
        },
        nameof(EditCurrentRecordingAsync));

    [RelayCommand]
    private Task NextAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_index + 1 >= _attachments.Count)
            {
                return;
            }

            _index++;
            await LoadCurrentAsync();
        },
        nameof(NextAsync));

    [RelayCommand]
    private Task PreviousAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_index <= 0)
            {
                return;
            }

            _index--;
            await LoadCurrentAsync();
        },
        nameof(PreviousAsync));

    private async Task LoadCurrentAsync()
    {
        var generation = ++_loadGeneration;
        ClearContent();
        FailureText = null;

        if (_index < 0 || _index >= _attachments.Count)
        {
            Title = AppConstants.APP_NAME;
            PositionText = string.Empty;
            UpdateNavigation();
            return;
        }

        var attachment = _attachments[_index];
        Title = $"{attachment.DisplayName} - {AppConstants.APP_NAME}";
        PositionText = string.Create(CultureInfo.InvariantCulture, $"{_index + 1} of {_attachments.Count}");
        UpdateNavigation();

        if (!AttachmentLocator.Exists(fileStore, attachment))
        {
            FailureText = "The file for this attachment is no longer on disk.";
            return;
        }

        try
        {
            if (attachment.Kind == AttachmentKind.Recording)
            {
                await LoadRecordingAsync(attachment, generation);
            }
            else
            {
                await LoadImageAsync(attachment, generation);
            }
        }
        catch (Exception exception) when (exception
            is RecordingFormatException or ImageDecodeException or IOException or UnauthorizedAccessException
            or ArgumentException or OutOfMemoryException or OverflowException)
        {
            // Every one of these means "this file is not what the row says it is", or is too large
            // to render. The viewer explains it in place instead of throwing a dialog over an
            // otherwise usable window.
            Log.Error($"Viewer - Attachment could not be opened. AttachmentId={attachment.Id}", exception);
            if (generation == _loadGeneration)
            {
                FailureText = Describe(exception);
            }
        }
    }

    /// <summary>Decodes on a worker thread and builds the bitmap here, on the UI thread.</summary>
    private async Task LoadImageAsync(Attachment attachment, int generation)
    {
        using var decoded = await Task.Run(() =>
        {
            using var stream = AttachmentLocator.OpenRead(fileStore, attachment);
            using MemoryStream buffer = new(ResolveCapacity(stream));
            stream.CopyTo(buffer);
            return codec.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        });

        if (_disposed || generation != _loadGeneration)
        {
            return;
        }

        ImageViewerViewModel viewer = new(BitmapFactory.FromDecodedImage(decoded))
        {
            CanEdit = attachment.Kind == AttachmentKind.Image,
            HasOriginal = attachmentService.HasOriginalImage(attachment),
            TextPrompt = () => Dialogs.PromptTextAsync(TEXT_PROMPT_TITLE, TEXT_PROMPT_MESSAGE, string.Empty)
        };
        viewer.SaveHandler = () => SaveMarksAsync(viewer, attachment);
        viewer.RevertHandler = () => RevertMarksAsync(attachment);
        viewer.AttachAnnotationEvents();
        ImageViewer = viewer;
    }

    /// <summary>Burns the marks into the file, keeps the original aside, and reloads the picture clean.</summary>
    private Task SaveMarksAsync(ImageViewerViewModel viewer, Attachment attachment) => ExecuteGuardedAsync(
        async () =>
        {
            var png = AnnotationComposer.ToPng(viewer.Image, viewer.Annotations.Items);
            var updated = await attachmentService.ReplaceImageAsync(attachment.Id, png, CancellationToken.None);
            await AdoptEditAsync(attachment, updated);
            Log.Info($"Viewer - marks saved - AttachmentId={attachment.Id} Marks={viewer.Annotations.Items.Count}");

            // The marked-up picture is the one to paste now, so it takes the unmarked capture's place on the clipboard.
            await onMarksSaved(attachment, png);
        },
        nameof(SaveMarksAsync));

    private Task RevertMarksAsync(Attachment attachment) => ExecuteGuardedAsync(
        async () =>
        {
            var confirmed = await Dialogs.ConfirmAsync(REVERT_TITLE, REVERT_MESSAGE, REVERT_CONFIRM);
            if (!confirmed)
            {
                return;
            }

            var updated = await attachmentService.RestoreOriginalImageAsync(attachment.Id, CancellationToken.None);
            await AdoptEditAsync(attachment, updated);
        },
        nameof(RevertMarksAsync));

    /// <summary>
    /// The row on disk changed. The instance in the list is shared with the attachments panel, so
    /// its file fields are rewritten in place, the panel is told, and the picture is reloaded.
    /// </summary>
    private async Task AdoptEditAsync(Attachment target, Attachment updated)
    {
        target.FileName = updated.FileName;
        target.ContentType = updated.ContentType;
        target.ByteSize = updated.ByteSize;
        target.Width = updated.Width;
        target.Height = updated.Height;
        target.LinkedPath = updated.LinkedPath;

        thumbnails.Invalidate(target.Id);
        await onAttachmentEdited(target);

        if (!_disposed)
        {
            await LoadCurrentAsync();
        }
    }

    private async Task LoadRecordingAsync(Attachment attachment, int generation)
    {
        var path = AttachmentLocator.GetPath(fileStore, attachment);
        var reader = await Task.Run(() => RecordingReader.OpenFile(path));

        if (_disposed || generation != _loadGeneration)
        {
            reader.Dispose();
            return;
        }

        if (reader.FrameCount == 0)
        {
            reader.Dispose();
            FailureText = "This recording contains no frames.";
            return;
        }

        Player = new RecordingPlayerViewModel(reader, codec, Log);
    }

    /// <summary>A pre-sized buffer, so reading a large attachment does not double its way there.</summary>
    private static int ResolveCapacity(Stream stream) =>
        stream.CanSeek && stream.Length is > 0 and <= int.MaxValue ? (int)stream.Length : 0;

    /// <summary>Detaches the content from its bindings first, and only then disposes it.</summary>
    private void ClearContent()
    {
        var player = Player;
        Player = null;
        player?.Dispose();

        var imageViewer = ImageViewer;
        ImageViewer = null;
        imageViewer?.Dispose();
    }

    private void UpdateNavigation()
    {
        CanGoPrevious = _index > 0;
        CanGoNext = _index >= 0 && _index + 1 < _attachments.Count;
    }
}
