using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const string TEMPLATE_ID_FORMAT = "D";

    private const string INSERT_TEMPLATE_NO_NOTE_MESSAGE = "Open a note to insert a template into.";

    /// <summary>Today's note and the templates.</summary>
    public DailyNoteCoordinator Daily { get; }

    /// <summary>Edit &gt; Insert Template: one entry per "Template: " note, refreshed after every database change.</summary>
    public ObservableCollection<MenuChoiceViewModel> InsertTemplateChoices { get; } = [];

    /// <summary>File &gt; New Note from Template: the same templates as <see cref="InsertTemplateChoices"/>.</summary>
    public ObservableCollection<MenuChoiceViewModel> NewFromTemplateChoices { get; } = [];

    /// <summary>Whether any template note exists; the two template submenus are disabled while none does.</summary>
    [ObservableProperty]
    public partial bool HasTemplates { get; set; }

    /// <summary>Ctrl+Shift+D: today's note, made from "Template: Daily" the first time each day.</summary>
    [RelayCommand]
    private Task OpenDailyNoteAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await FlushOpenTemplatesAsync();
            await Daily.OpenTodayAsync(CancellationToken.None);
        },
        nameof(OpenDailyNoteAsync));

    [RelayCommand]
    private Task CreateTemplateAsync() => ExecuteGuardedAsync(
        () => Daily.CreateTemplateAsync(CancellationToken.None),
        nameof(CreateTemplateAsync));

    /// <summary>Edit &gt; Insert Template: the expanded template at the caret, as one undo step.</summary>
    [RelayCommand]
    private Task InsertTemplateAsync(string templateId) => ExecuteGuardedAsync(
        async () =>
        {
            var view = View;
            var tab = SelectedTab;
            if (view == null || tab is not { CanAppend: true })
            {
                StatusBar.ShowTransientMessage(INSERT_TEMPLATE_NO_NOTE_MESSAGE);
                return;
            }

            await FlushOpenTemplatesAsync();
            await Daily.InsertTemplateAsync(Guid.Parse(templateId), view, tab.Title, CancellationToken.None);
        },
        nameof(InsertTemplateAsync));

    /// <summary>File &gt; New Note from Template.</summary>
    [RelayCommand]
    private Task NewNoteFromTemplateAsync(string templateId) => ExecuteGuardedAsync(
        async () =>
        {
            await FlushOpenTemplatesAsync();
            await Daily.CreateFromTemplateAsync(Guid.Parse(templateId), CancellationToken.None);
        },
        nameof(NewNoteFromTemplateAsync));

    /// <summary>Saves any open template tab first: a template is read from the database, and typing in it may not be there yet.</summary>
    private async Task FlushOpenTemplatesAsync()
    {
        foreach (var tab in OpenTabs.ToList())
        {
            if (tab.Title.StartsWith(AppConstants.TEMPLATE_TITLE_PREFIX, StringComparison.OrdinalIgnoreCase))
            {
                await tab.FlushAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>Rebuilds the template submenus, only when the set of templates or their names changed.</summary>
    /// <remarks>
    /// Called on load and after every database change, the shell's own autosaves included, so a template
    /// appears, renames and disappears without a restart. An unchanged list leaves the menus alone.
    /// </remarks>
    internal async Task RefreshTemplatesAsync(CancellationToken cancellationToken)
    {
        var templates = await _notes.ListTemplatesAsync(cancellationToken);
        var unchanged = templates.Count == InsertTemplateChoices.Count
            && templates.Select(template => template.Id.ToString(TEMPLATE_ID_FORMAT, CultureInfo.InvariantCulture))
                .SequenceEqual(InsertTemplateChoices.Select(choice => choice.Parameter), StringComparer.Ordinal)
            && templates.Select(template => DailyNoteCoordinator.TemplateNameOf(template.Title))
                .SequenceEqual(InsertTemplateChoices.Select(choice => choice.Label), StringComparer.Ordinal);
        if (unchanged)
        {
            return;
        }

        InsertTemplateChoices.Clear();
        NewFromTemplateChoices.Clear();
        foreach (var template in templates)
        {
            var id = template.Id.ToString(TEMPLATE_ID_FORMAT, CultureInfo.InvariantCulture);
            var name = DailyNoteCoordinator.TemplateNameOf(template.Title);
            InsertTemplateChoices.Add(new MenuChoiceViewModel(name, id, InsertTemplateCommand));
            NewFromTemplateChoices.Add(new MenuChoiceViewModel(name, id, NewNoteFromTemplateCommand));
        }

        HasTemplates = templates.Count > 0;
    }
}
