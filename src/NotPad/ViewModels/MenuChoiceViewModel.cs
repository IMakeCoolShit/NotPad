using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>One generated entry in a menu whose contents are not known until runtime.</summary>
/// <remarks>
/// <para>
/// Each item carries its own command and parameter so the menu binds within the item's data context: Avalonia hosts
/// menus in a popup, where a <c>$parent</c> binding up the visual tree is not reliable.
/// </para>
/// <para>
/// <see cref="IsChecked"/> is maintained only for the short lists; the language menu has hundreds of entries and the
/// current language is already on the status bar.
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
