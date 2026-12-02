namespace NotPad.ViewModels;

/// <summary>The tabs of the right-hand column, in the tab control's order. Persisted by name, so a removed tab's stored name just falls back to Quick Notes.</summary>
internal enum RightPanelTab
{
    QuickNotes = 0,
    Todos = 1
}
