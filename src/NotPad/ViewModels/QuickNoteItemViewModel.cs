using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>The verbs a quick note card can ask its panel to perform.</summary>
internal interface IQuickNoteCommands
{
    public Task InsertQuickNoteAsync(Guid quickNoteId);

    public Task DeleteQuickNoteAsync(Guid quickNoteId);

    /// <summary>Saves an inline edit; a blank text is refused and the card stays in edit.</summary>
    public Task EditQuickNoteAsync(Guid quickNoteId, string text);

    /// <summary>Copies the card's text, or the selected cards' when this card is one of several selected.</summary>
    public Task CopyQuickNoteAsync(Guid quickNoteId);

    public Task TogglePinAsync(Guid quickNoteId);

    /// <summary>Moves the card <paramref name="step"/> places within its group (pinned or not).</summary>
    public Task MoveAsync(Guid quickNoteId, int step);

    /// <summary>Appends the card to another note, picked inline, and removes it here.</summary>
    public Task SendToNoteAsync(Guid quickNoteId);

    /// <summary>Makes a new note of the card, removes the card and opens the note.</summary>
    public Task MoveToNewNoteAsync(Guid quickNoteId);
}

/// <summary>One card in the quick notes panel.</summary>
/// <remarks>
/// The model is replaced, never mutated in place for text, through <see cref="Apply"/>, so a refresh that brings an edit
/// made elsewhere raises every dependent property at once.
/// </remarks>
internal sealed partial class QuickNoteItemViewModel(QuickNote quickNote, IQuickNoteCommands commands) : ObservableObject
{
    internal const int PREVIEW_MAX_CHARS = 240;
    private const int JUST_NOW_SECONDS = 60;
    private const int MINUTES_AGO_LIMIT = 60;
    private const string EDITED_SUFFIX = " · edited";

    private QuickNote _model = quickNote;

    public Guid Id => _model.Id;

    /// <summary>The stored row, so an undone insertion or delete can put the card back exactly as it was.</summary>
    internal QuickNote Model => _model;

    public string Text => _model.Text;

    public DateTime CreatedUtc => _model.CreatedUtc;

    public bool IsPinned => _model.IsPinned;

    public bool IsEdited => _model.UpdatedUtc != null;

    public bool IsTruncated => _model.Text.Length > PREVIEW_MAX_CHARS;

    /// <summary>The card shows the start of a long jot until expanded; the whole text goes into the note on insert.</summary>
    public string Preview => IsTruncated
        ? _model.Text.Substring(0, PREVIEW_MAX_CHARS).TrimEnd() + "…"
        : _model.Text;

    public string DisplayText => IsExpanded ? Text : Preview;

    /// <summary>The label of the link that expands or collapses a long card.</summary>
    public string ExpandText => IsExpanded ? "less" : "more";

    public string CreatedText
    {
        get
        {
            var age = DateTime.UtcNow - _model.CreatedUtc;
            var created = age.TotalSeconds < JUST_NOW_SECONDS
                ? "just now"
                : age.TotalMinutes < MINUTES_AGO_LIMIT
                    ? string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalMinutes} min ago")
                    : _model.CreatedUtc.ToLocalTime().ToString(AppConstants.DISPLAY_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
            return IsEdited ? created + EDITED_SUFFIX : created;
        }
    }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    [ObservableProperty]
    public partial string EditText { get; set; } = string.Empty;

    /// <summary>Takes a newer copy of the row: text, pin and edit time.</summary>
    internal void Apply(QuickNote updated)
    {
        _model = updated;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(IsEdited));
        OnPropertyChanged(nameof(CreatedText));
        OnPropertyChanged(nameof(IsTruncated));
    }

    /// <summary>"N min ago" moves on with the clock; the panel calls this on a timer.</summary>
    internal void RaiseAges() => OnPropertyChanged(nameof(CreatedText));

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(ExpandText));
    }

    [RelayCommand]
    private Task InsertAsync() => commands.InsertQuickNoteAsync(Id);

    [RelayCommand]
    private Task DeleteAsync() => commands.DeleteQuickNoteAsync(Id);

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void BeginEdit()
    {
        EditText = Text;
        IsEditing = true;
    }

    [RelayCommand]
    private Task CommitEditAsync() => commands.EditQuickNoteAsync(Id, EditText);

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
        EditText = string.Empty;
    }

    [RelayCommand]
    private Task CopyAsync() => commands.CopyQuickNoteAsync(Id);

    [RelayCommand]
    private Task TogglePinAsync() => commands.TogglePinAsync(Id);

    [RelayCommand]
    private Task MoveUpAsync() => commands.MoveAsync(Id, -1);

    [RelayCommand]
    private Task MoveDownAsync() => commands.MoveAsync(Id, 1);

    [RelayCommand]
    private Task SendToNoteAsync() => commands.SendToNoteAsync(Id);

    [RelayCommand]
    private Task MoveToNewNoteAsync() => commands.MoveToNewNoteAsync(Id);
}
