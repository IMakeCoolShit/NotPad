using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>One generated entry in a menu whose contents are not known until runtime.</summary>
/// <remarks>
/// <para>
/// The Language and Display submenus are built from lists the application discovers — the
/// TextMate grammar corpus and the attached monitors — so their items cannot be written in XAML.
/// Giving each item its own command and parameter is what lets the menu bind entirely within the
/// item's own data context, instead of reaching up the visual tree for the shell's command. That
/// matters here specifically: Avalonia hosts menus in a popup, so the visual-tree walk a
/// <c>$parent</c> binding needs is not reliably available.
/// </para>
/// <para>
/// <see cref="IsChecked"/> is only maintained for the short lists. The language menu has several
/// hundred entries and the current language is already on the status bar, so ticking one of them
/// would cost a full scan on every tab switch to say something the user can already see.
/// </para>
/// </remarks>
internal sealed partial class MenuChoiceViewModel(string label, string parameter, ICommand command) : ObservableObject
{
    public string Label => label;

    /// <summary>Passed to <see cref="Command"/> as the command parameter.</summary>
    public string Parameter => parameter;

    public ICommand Command => command;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}
