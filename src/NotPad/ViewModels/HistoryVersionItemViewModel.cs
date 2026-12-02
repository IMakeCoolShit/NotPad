using System.Globalization;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>One kept version in the history list: when, why, and how big.</summary>
internal sealed class HistoryVersionItemViewModel(NoteVersionSummary summary)
{
    internal const string CREATED_FORMAT = "yyyy-MM-dd HH:mm";
    internal const string FALLBACK_REASON = "Saved version";

    public Guid Id => summary.Id;

    public DateTime CreatedUtc => summary.CreatedUtc;

    public string CreatedText => summary.CreatedUtc.ToLocalTime().ToString(CREATED_FORMAT, CultureInfo.InvariantCulture);

    public string ReasonText => DescribeReason(summary.Reason);

    public string SizeText => string.Create(CultureInfo.InvariantCulture, $"{summary.CharCount:N0} chars");

    /// <summary>Why the version was kept, in words. A reason added later and not yet described reads "Saved version".</summary>
    internal static string DescribeReason(NoteVersionReason reason) => reason switch
    {
        NoteVersionReason.Autosave => "Before editing",
        NoteVersionReason.BeforeRestore => "Before a restore",
        NoteVersionReason.BeforeFileReload => "Before reloading from the file",
        NoteVersionReason.BeforeSyncImport => "Before a sync import",
        NoteVersionReason.BeforeLinkRename => "Before a link rename",
        NoteVersionReason.BeforeTodoToggle => "Before ticking a todo",
        NoteVersionReason.BeforeFileSave => "Before saving to the file",
        NoteVersionReason.BeforeJotUndo => "Before undoing a quick note",
        _ => FALLBACK_REASON
    };
}
