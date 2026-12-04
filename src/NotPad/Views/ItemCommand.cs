using System.Windows.Input;
using Avalonia.Controls;

namespace NotPad.Views;

/// <summary>Runs a command of the item a tile or card is bound to, from a gesture handler in code-behind.</summary>
internal static class ItemCommand
{
    /// <summary>Executes the command <paramref name="selector"/> picks, when the sender is bound to a <typeparamref name="T"/> and the command can run.</summary>
    internal static void Invoke<T>(object? sender, Func<T, ICommand> selector)
        where T : class
    {
        if (sender is Control { DataContext: T item })
        {
            var command = selector(item);
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }
        }
    }
}
