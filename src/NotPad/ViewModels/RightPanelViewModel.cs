using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The right-hand column: a tab per per-note panel, the last one chosen remembered.</summary>
/// <remarks>
/// <para>
/// Quick notes used to own the column outright. The current note's todos belong beside it, so the
/// column became a tab container and each panel keeps its own ViewModel; this one only knows which
/// tab is showing.
/// </para>
/// <para>
/// <b>A failed save of the tab choice is logged and forgotten.</b> It is a preference; the visible
/// change stands and the next launch simply opens on the previous tab.
/// </para>
/// </remarks>
internal sealed partial class RightPanelViewModel(
    QuickNotesPanelViewModel quickNotes,
    IAppMetaRepository appMeta,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log)
{
    private bool _loading;

    public QuickNotesPanelViewModel QuickNotes => quickNotes;

    /// <summary>The current note's todos, once the shell has built it; its tab is hidden while this is null.</summary>
    [ObservableProperty]
    public partial TodoPanelViewModel? Todos { get; set; }

    /// <summary>Whether the column itself is showing. Set by the shell; a hidden list never queries.</summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    [ObservableProperty]
    public partial RightPanelTab SelectedTab { get; set; }

    /// <summary>The tab control's index, which is the enum value. A tab without a panel yet is ignored.</summary>
    public int SelectedTabIndex
    {
        get => (int)SelectedTab;
        set
        {
            var tab = (RightPanelTab)value;
            if (IsAvailable(tab))
            {
                SelectedTab = tab;
            }
        }
    }

    /// <summary>Restores the tab chosen last session. An unknown, missing or unavailable value leaves Quick Notes showing.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var stored = await appMeta.GetAsync(AppConstants.META_KEY_RIGHT_PANEL_TAB, cancellationToken);
        if (!Enum.TryParse<RightPanelTab>(stored, ignoreCase: true, out var tab) || !IsAvailable(tab))
        {
            return;
        }

        _loading = true;
        try
        {
            SelectedTab = tab;
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnTodosChanged(TodoPanelViewModel? value) => UpdateActivePanels();

    partial void OnIsVisibleChanged(bool value) => UpdateActivePanels();

    partial void OnSelectedTabChanged(RightPanelTab value)
    {
        OnPropertyChanged(nameof(SelectedTabIndex));
        UpdateActivePanels();

        if (!_loading)
        {
            _ = ExecuteGuardedAsync(() => PersistSelectedTabAsync(value), nameof(PersistSelectedTabAsync));
        }
    }

    /// <summary>A tab whose panel exists in this build; the tab control keeps hidden placeholders at the others' indexes.</summary>
    private bool IsAvailable(RightPanelTab tab) => tab switch
    {
        RightPanelTab.QuickNotes => true,
        RightPanelTab.Todos => Todos != null,
        _ => false
    };

    private void UpdateActivePanels()
    {
        if (Todos != null)
        {
            Todos.IsActive = IsVisible && SelectedTab == RightPanelTab.Todos;
        }
    }

    private async Task PersistSelectedTabAsync(RightPanelTab tab)
    {
        try
        {
            await appMeta.SetAsync(AppConstants.META_KEY_RIGHT_PANEL_TAB, tab.ToString(), CancellationToken.None);
        }
        catch (Exception exception) when (exception is DataStoreException or InvalidOperationException)
        {
            Log.Warn($"RightPanelViewModel - tab choice not saved - Tab={tab} Error={exception.Message}");
        }
    }
}
