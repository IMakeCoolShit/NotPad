namespace NotPad.Models;

/// <summary>Quick note and tray preferences, persisted in <c>app_meta</c> as JSON.</summary>
/// <remarks>
/// A plain settable class, as <see cref="CapturePreferences"/> is, so a shape change degrades to the defaults: JSON
/// written before a property existed leaves that property at the initialiser's value. Only
/// <c>NotesPreferencesStore</c> writes it, so two writers never overwrite each other's fields.
/// </remarks>
internal sealed class NotesPreferences
{
    public QuickCaptureTarget CaptureTarget { get; set; } = QuickCaptureTarget.CurrentNote;

    /// <summary>
    /// Whether the user chose <see cref="CaptureTarget"/> in the box's picker. Until they do, jots go to the open note:
    /// earlier builds saved their Inbox default as if it were a choice, and that must not stick.
    /// </summary>
    public bool TargetPicked { get; set; }

    /// <summary>The chosen note when <see cref="CaptureTarget"/> is <see cref="QuickCaptureTarget.Note"/>.</summary>
    public Guid? TargetNoteId { get; set; }

    /// <summary>The chosen note's title when it was picked, shown until the note itself is loaded.</summary>
    public string? TargetTitle { get; set; }

    /// <summary>Notes recently sent to, newest first, capped at <c>AppConstants.QUICK_CAPTURE_MAX_RECENT_TARGETS</c>.</summary>
    public List<RecentTarget> RecentTargets { get; set; } = [];

    /// <summary>Whether appended jots start with a timestamp. Off by default.</summary>
    public bool StampJots { get; set; }

    /// <summary>Whether closing the window keeps NotPad running in the tray, so the hotkey stays alive.</summary>
    public bool KeepRunningInTray { get; set; } = true;

    /// <summary>Whether the one-time "still running in the tray" notice has been shown.</summary>
    public bool TrayNoticeShown { get; set; }

    /// <summary>Where the quick-note box was last placed on each screen, capped at <c>AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS</c>.</summary>
    public List<BoxPlacement> BoxPlacements { get; set; } = [];
}
