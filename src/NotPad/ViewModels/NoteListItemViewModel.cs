using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>What a note row in the side panel can ask the shell to do.</summary>
/// <remarks>
/// <para>
/// A narrow seam, deliberately. The alternative was an event per row, which means subscribing and
/// unsubscribing two hundred handlers on every search keystroke and leaking the ones that are
/// missed. Rows are rebuilt constantly; the shell is not. Handing the row a reference to the
/// shell's three verbs makes the lifetime question disappear.
/// </para>
/// </remarks>
internal interface INoteListCommands
{
    public Task OpenNoteAsync(Guid noteId);

    public Task RenameNoteAsync(Guid noteId);

    public Task DeleteNoteAsync(Guid noteId);
}

/// <summary>One row in the notes list. A projection, never a document.</summary>
/// <remarks>
/// <para>
/// This wraps <see cref="NoteSummary"/>, which never carries the body (at most a short search
/// snippet). That is the whole
/// point of the side panel's design: the list shows every note the user has ever made, and it has
/// to stay cheap whether that is five notes or five hundred.
/// </para>
/// </remarks>
internal sealed partial class NoteListItemViewModel(
    NoteSummary summary,
    string languageDisplayName,
    INoteListCommands commands) : ObservableObject
{
    public Guid Id => summary.Id;

    /// <summary>
    /// The note's title, or the same placeholder the tab strip shows for a blank one.
    /// </summary>
    /// <remarks>
    /// This used to read "(untitled)" while <c>HeaderText</c> on the tab read "Untitled", so the
    /// side panel and the tab strip disagreed about the name of the same note.
    /// </remarks>
    [ObservableProperty]
    public partial string Title { get; private set; } = ToDisplayTitle(summary.Title);

    public string LanguageDisplayName => languageDisplayName;

    /// <summary>The badge count. Observable so one attachment change does not rebuild the board.</summary>
    /// <remarks>
    /// Taking a screenshot used to re-run the two-hundred-row summary query — which carries a
    /// correlated per-row <c>COUNT(*)</c> — and then clear and refill the collection, losing the
    /// selection and the scroll position each time, in order to change one integer.
    /// </remarks>
    [ObservableProperty]
    public partial int AttachmentCount { get; set; } = summary.AttachmentCount;

    public bool HasAttachments => AttachmentCount > 0;

    public bool HasLinkedFile => summary.HasLinkedFile;

    /// <summary>The body text around a search match, shown under the title.</summary>
    public string? Snippet => summary.Snippet;

    public bool HasSnippet => !string.IsNullOrEmpty(summary.Snippet);

    public string UpdatedText =>
        summary.UpdatedUtc.ToLocalTime().ToString(AppConstants.DISPLAY_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);

    /// <summary>A short, human "when it changed" — "12 min ago", "yesterday 09:10", else the date.</summary>
    public string RelativeUpdatedText =>
        AttachmentItemViewModel.FormatRelative(summary.UpdatedUtc.ToLocalTime(), DateTime.Now);

    public string TooltipText => string.Create(
        CultureInfo.InvariantCulture,
        $"{Title}\n{languageDisplayName} - {AttachmentCount} attachment(s)\nUpdated {UpdatedText}");

    /// <summary>Follows a rename or an automatic title in place, so the board is not rebuilt for one row.</summary>
    public void ApplyTitle(string title) => Title = ToDisplayTitle(title);

    partial void OnAttachmentCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(TooltipText));
    }

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(TooltipText));

    private static string ToDisplayTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? AppConstants.UNTITLED_NOTE_TITLE : title;

    [RelayCommand]
    private Task OpenAsync() => commands.OpenNoteAsync(Id);

    [RelayCommand]
    private Task RenameAsync() => commands.RenameNoteAsync(Id);

    [RelayCommand]
    private Task DeleteAsync() => commands.DeleteNoteAsync(Id);
}
