using Avalonia;

namespace NotPad.Views.Controls;

/// <summary>A click in the editor's function column: the lines the menu acts on, and where to open it.</summary>
/// <remarks>The editor raises it; the host builds and opens the menu, so the control knows nothing about menus.</remarks>
internal sealed class FunctionMenuRequestEventArgs(long startLine, long endLine, Point position) : EventArgs
{
    /// <summary>First target line, zero-based.</summary>
    public long StartLine { get; } = startLine;

    /// <summary>Last target line, zero-based, inclusive.</summary>
    public long EndLine { get; } = endLine;

    /// <summary>The click, in the editor's coordinates.</summary>
    public Point Position { get; } = position;
}
