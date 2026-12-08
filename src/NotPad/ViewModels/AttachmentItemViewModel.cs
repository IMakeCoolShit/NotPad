using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>What an attachment tile can ask the panel to do.</summary>
/// <remarks>
/// Same reasoning as <see cref="INoteListCommands"/>: tiles are rebuilt whenever the selected
/// note changes, the panel is not, and a per-tile event would be a subscription to leak.
/// </remarks>
internal interface IAttachmentCommands
{
    public Task OpenAttachmentAsync(Guid attachmentId);

    public Task RenameAttachmentAsync(Guid attachmentId);

    public Task DeleteAttachmentAsync(Guid attachmentId);

    public Task OpenAttachmentExternallyAsync(Guid attachmentId);

    public Task MarkUpAttachmentAsync(Guid attachmentId);

    public Task EditVideoAttachmentAsync(Guid attachmentId);

    /// <summary>True when an edit of the recording <paramref name="attachmentId"/> is kept, waiting to be carried on with.</summary>
    public bool HasKeptEdit(Guid attachmentId) => false;

    public Task RevealAttachmentAsync(Guid attachmentId);

    public Task CopyAttachmentAsync(Guid attachmentId);

    public void ReportDragFailure(Guid attachmentId, Exception exception);
}

/// <summary>One thumbnail tile: the attachment's label, badge, size and preview.</summary>
/// <remarks>
/// <para>
/// The tile does not own its bitmap: <c>IThumbnailService</c> shares one instance per attachment, so a tile never
/// disposes it.
/// </para>
/// <para>
/// A file deleted outside the app shows as <see cref="IsFileMissing"/>; the row is kept for the user to decide.
/// </para>
/// </remarks>
internal sealed partial class AttachmentItemViewModel(
    Attachment attachment,
    bool fileExists,
    IAttachmentCommands commands) : ObservableObject
{
    private const string IMAGE_BADGE = "IMG";
    private const string RECORDING_BADGE = "REC";
    private const string FILE_BADGE = "FILE";
    private const string EDIT_VIDEO_HEADER = "Edit video...";
    private const string CONTINUE_EDITING_HEADER = "Continue editing...";
    private const int FRESH_HIGHLIGHT_MS = 2500;
    private const int JUST_NOW_SECONDS = 60;
    private const int MINUTES_AGO_LIMIT = 60;

    public Guid Id => attachment.Id;

    public DateTime CreatedUtc => attachment.CreatedUtc;

    public long ByteSize => attachment.ByteSize;

    /// <summary>Part of the panel's current selection. Batch verbs act on every selected tile.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>True for a moment after the tile arrives, so the eye is drawn to it.</summary>
    [ObservableProperty]
    public partial bool IsFresh { get; set; }

    /// <summary>"just now", "12 min ago", "today 14:32", "yesterday 09:10", else the date.</summary>
    public string RelativeCreatedText => FormatRelative(attachment.CreatedUtc.ToLocalTime(), DateTime.Now);

    /// <summary>Lights the tile up briefly; the highlight clears itself.</summary>
    public void MarkFresh()
    {
        IsFresh = true;
        DispatcherTimer.RunOnce(() => IsFresh = false, TimeSpan.FromMilliseconds(FRESH_HIGHLIGHT_MS));
    }

    internal static string FormatRelative(DateTime created, DateTime now)
    {
        var age = now - created;
        if (age < TimeSpan.FromSeconds(JUST_NOW_SECONDS) && age >= TimeSpan.Zero)
        {
            return "just now";
        }

        if (age < TimeSpan.FromMinutes(MINUTES_AGO_LIMIT) && age >= TimeSpan.Zero)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalMinutes} min ago");
        }

        var time = created.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (created.Date == now.Date)
        {
            return "today " + time;
        }

        if (created.Date == now.Date.AddDays(-1))
        {
            return "yesterday " + time;
        }

        return created.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    public AttachmentKind Kind => attachment.Kind;

    public bool IsRecording => attachment.Kind == AttachmentKind.Recording;

    public bool IsFile => attachment.Kind == AttachmentKind.File;

    /// <summary>True when the bytes live at the user's original path, not in the store.</summary>
    public bool IsLinked => attachment.LinkedPath != null;

    /// <summary>Images and generic files go to the operating system; recordings have no handler there.</summary>
    public bool CanOpenExternally => attachment.Kind != AttachmentKind.Recording && !IsFileMissing;

    /// <summary>Images with bytes on disk can be drawn on; recordings and generic files cannot.</summary>
    public bool CanMarkUp => attachment.Kind == AttachmentKind.Image && !IsFileMissing;

    /// <summary>Recordings and MP4 videos with bytes on disk can be trimmed and cut.</summary>
    public bool CanEditVideo => RecordingEditService.IsEditableKind(attachment) && !IsFileMissing;

    /// <summary>A kept edit waits for this recording: the tile says "Continue editing" and opens it where it was left.</summary>
    public bool HasKeptEdit => CanEditVideo && commands.HasKeptEdit(Id);

    /// <summary>The menu's words for opening the editor: carrying on with a kept edit, or starting one.</summary>
    public string EditVideoHeader => HasKeptEdit ? CONTINUE_EDITING_HEADER : EDIT_VIDEO_HEADER;

    /// <summary>Looks again for a kept edit, after the editor closes.</summary>
    public void RefreshKeptEdit()
    {
        OnPropertyChanged(nameof(HasKeptEdit));
        OnPropertyChanged(nameof(EditVideoHeader));
    }

    /// <summary>An MP4 recording: a generic file to the store, a recording to the user.</summary>
    public bool IsVideo => attachment.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    public string KindBadge => IsVideo ? RECORDING_BADGE : attachment.Kind switch
    {
        AttachmentKind.Recording => RECORDING_BADGE,
        AttachmentKind.File => FILE_BADGE,
        _ => IMAGE_BADGE
    };

    /// <summary>False while the panel's filter box excludes this tile.</summary>
    [ObservableProperty]
    public partial bool IsMatch { get; set; } = true;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = attachment.DisplayName;

    [ObservableProperty]
    public partial bool IsFileMissing { get; set; } = !fileExists;

    [ObservableProperty]
    public partial Bitmap? Thumbnail { get; set; }

    public string SizeText => ByteSizeConverter.Format(attachment.ByteSize);

    public string CreatedText =>
        attachment.CreatedUtc.ToLocalTime().ToString(AppConstants.DISPLAY_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);

    public string DetailText
    {
        get
        {
            if (IsFileMissing)
            {
                return IsLinked ? "linked file missing" : "file missing";
            }

            if (IsLinked)
            {
                return "linked - " + SizeText;
            }

            if (attachment.DurationMs.HasValue)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{DurationConverter.Format(attachment.DurationMs.Value)} - {SizeText}");
            }

            if (attachment.Width.HasValue && attachment.Height.HasValue)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{attachment.Width.Value}x{attachment.Height.Value} - {SizeText}");
            }

            return SizeText;
        }
    }

    public string TooltipText => string.Create(
        CultureInfo.InvariantCulture,
        $"{DisplayName}\n{DetailText}\nAdded {CreatedText}{(IsLinked ? "\nLinked to " + attachment.LinkedPath : string.Empty)}");

    /// <summary>Replaces the label after a rename, without rebuilding the whole panel.</summary>
    public void ApplyRename(string displayName)
    {
        attachment.DisplayName = displayName;
        DisplayName = displayName;
    }

    /// <summary>Logs a drag that the platform refused; the tile itself is unaffected.</summary>
    public void ReportDragFailure(Exception exception) => commands.ReportDragFailure(Id, exception);

    /// <summary>Marks the tile as pointing at bytes that are no longer on disk.</summary>
    public void MarkFileMissing() => IsFileMissing = true;

    /// <summary>The bytes behind the tile changed: size, dimensions and the link state may all differ.</summary>
    public void NotifyFileChanged()
    {
        IsFileMissing = false;
        OnPropertyChanged(nameof(ByteSize));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(TooltipText));
        OnPropertyChanged(nameof(IsLinked));
        OnPropertyChanged(nameof(CanOpenExternally));
    }

    partial void OnIsFileMissingChanged(bool value)
    {
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(TooltipText));
        OnPropertyChanged(nameof(CanOpenExternally));
        OnPropertyChanged(nameof(CanMarkUp));
        OnPropertyChanged(nameof(CanEditVideo));
        RefreshKeptEdit();
    }

    partial void OnDisplayNameChanged(string value) => OnPropertyChanged(nameof(TooltipText));

    [RelayCommand]
    private Task OpenAsync() => commands.OpenAttachmentAsync(Id);

    [RelayCommand]
    private Task MarkUpAsync() => commands.MarkUpAttachmentAsync(Id);

    [RelayCommand]
    private Task EditVideoAsync() => commands.EditVideoAttachmentAsync(Id);

    [RelayCommand]
    private Task RenameAsync() => commands.RenameAttachmentAsync(Id);

    [RelayCommand]
    private Task DeleteAsync() => commands.DeleteAttachmentAsync(Id);

    [RelayCommand]
    private Task OpenExternallyAsync() => commands.OpenAttachmentExternallyAsync(Id);

    [RelayCommand]
    private Task RevealAsync() => commands.RevealAttachmentAsync(Id);

    [RelayCommand]
    private Task CopyAsync() => commands.CopyAttachmentAsync(Id);
}
