using System.Buffers;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The Export dialog's Name box, as every major editor has one: filled with "{recording} (edited)" until something else
/// is typed, checked as it is typed, and kept with the edit so a closed editor opens with the same name. A name another
/// tile of the note already has is not refused: the dialog says the save will be numbered, and it is.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string EXPORT_NAME_EMPTY_MESSAGE = "Give the video a name.";
    internal const string EXPORT_NAME_CHARACTERS_MESSAGE = "A name can't have any of these in it: \\ / : * ? \" < > |";
    private const string EXPORT_NAME_TAKEN_FORMAT = "This note already has a video called “{0}”, so this one will be saved as “{1}”.";

    private static readonly SearchValues<char> _forbiddenExportNameChars = SearchValues.Create("\\/:*?\"<>|");

    /// <summary>True once something has been typed in the Name box (or a typed name was kept): it is no longer filled in.</summary>
    private bool _exportNameTyped;

    /// <summary>True while the box is filled in by the editor, which is not typing.</summary>
    private bool _fillingExportName;

    /// <summary>The Name box: without the file's ending, which the save adds as it always did.</summary>
    [ObservableProperty]
    public partial string ExportName { get; set; } = string.Empty;

    /// <summary>Why the name cannot be used, in plain words; empty when it can.</summary>
    public string ExportNameError =>
        !_exportNameTyped ? string.Empty
        : TypedExportName.Length == 0 ? EXPORT_NAME_EMPTY_MESSAGE
        : ExportName.AsSpan().ContainsAny(_forbiddenExportNameChars) || ExportName.Any(char.IsControl) ? EXPORT_NAME_CHARACTERS_MESSAGE
        : string.Empty;

    public bool HasExportNameError => ExportNameError.Length > 0;

    /// <summary>"This note already has a video called …, so this one will be saved as … (2)"; empty when the name is free.</summary>
    public string ExportNameNotice
    {
        get
        {
            if (HasExportNameError || !_exportNameTyped)
            {
                return string.Empty;
            }

            var wanted = ExportDisplayName;
            var free = RecordingEditService.FreeName(wanted, _existingNames());
            return free == wanted ? string.Empty : string.Format(CultureInfo.CurrentCulture, EXPORT_NAME_TAKEN_FORMAT, wanted, free);
        }
    }

    public bool HasExportNameNotice => ExportNameNotice.Length > 0;

    /// <summary>The name the save goes under, before any number: what was typed, with the recording's own ending.</summary>
    private string ExportDisplayName => TypedExportName + ExportNameEnding;

    /// <summary>
    /// What was typed, trimmed, without a video file's ending typed at its end ("Demo.mp4" is "Demo"): the save adds the
    /// ending itself, so it is never there twice.
    /// </summary>
    private string TypedExportName
    {
        get
        {
            var name = ExportName.Trim();
            foreach (var ending in (ReadOnlySpan<string>)[AppConstants.MP4_EXTENSION, AppConstants.RECORDING_EXTENSION])
            {
                if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                {
                    return name[..^ending.Length].TrimEnd();
                }
            }

            return name;
        }
    }

    /// <summary>".nxrec" or ".mp4" when the recording's name (as saved) ends so, as the edited name keeps it; else nothing.</summary>
    private string ExportNameEnding
    {
        get
        {
            var extension = Path.GetExtension(SourceNameAsSaved);
            return extension.Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase)
                || extension.Equals(AppConstants.MP4_EXTENSION, StringComparison.OrdinalIgnoreCase)
                ? extension
                : string.Empty;
        }
    }

    /// <summary>
    /// The recording's name with the ending the save will have: a .nxrec with clips added is saved as an MP4, so its
    /// name is checked, numbered and filled in as the .mp4 it will be, not as a .nxrec that is never written.
    /// </summary>
    private string SourceNameAsSaved
    {
        get
        {
            var name = _source.DisplayName.Trim();
            return Edits is { } edits && UsesWorkingVideo(edits) && Path.GetExtension(name).Equals(AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase)
                ? Path.ChangeExtension(name, AppConstants.MP4_EXTENSION)
                : name;
        }
    }

    /// <summary>The name kept with the edit: the one typed, or null while the box is still filled in.</summary>
    private string? KeptExportName => _exportNameTyped && !HasExportNameError ? TypedExportName : null;

    /// <summary>
    /// Reserves the save's name: the typed one (numbered if the note has it already), or the usual "(edited)" name
    /// while nothing has been typed.
    /// </summary>
    private EditedNameReservation ReserveExportName() => _exportNameTyped
        ? _edits.ReserveName(ExportDisplayName, _existingNames())
        : _edits.ReserveEditedName(SourceNameAsSaved, _existingNames());

    /// <summary>Fills the box with the usual name, unless something has been typed in it.</summary>
    private void FillExportName()
    {
        if (_exportNameTyped)
        {
            return;
        }

        var name = RecordingEditService.EditedName(SourceNameAsSaved, _existingNames());
        var ending = ExportNameEnding;
        _fillingExportName = true;
        try
        {
            ExportName = ending.Length > 0 && name.EndsWith(ending, StringComparison.OrdinalIgnoreCase) ? name[..^ending.Length] : name;
        }
        finally
        {
            _fillingExportName = false;
        }
    }

    /// <summary>Puts the name kept with the edit back in the box, as if typed.</summary>
    private async Task ResumeExportNameAsync()
    {
        var kept = await _edits.LoadKeptExportNameAsync(_source, _lifetime.Token);
        if (string.IsNullOrWhiteSpace(kept) || _disposed || _exportNameTyped)
        {
            return;
        }

        _exportNameTyped = true;
        _fillingExportName = true;
        try
        {
            ExportName = kept;
        }
        finally
        {
            _fillingExportName = false;
        }
    }

    partial void OnExportNameChanged(string value)
    {
        if (!_fillingExportName)
        {
            _exportNameTyped = true;
            if (Edits is { } edits)
            {
                ScheduleKeep(edits);
            }
        }

        OnPropertyChanged(nameof(ExportNameError));
        OnPropertyChanged(nameof(HasExportNameError));
        OnPropertyChanged(nameof(ExportNameNotice));
        OnPropertyChanged(nameof(HasExportNameNotice));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveToolTip));
        SaveCommand.NotifyCanExecuteChanged();
    }
}
