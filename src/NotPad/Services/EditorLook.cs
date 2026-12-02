namespace NotPad.Services;

/// <summary>
/// The editor's look chosen in Settings: font, line spacing and the current-line band. One shared instance; every editor
/// reads it when it is shown and repaints on <see cref="Changed"/>.
/// </summary>
internal static class EditorLook
{
    /// <summary>The default font list: the first one installed wins.</summary>
    internal const string DEFAULT_FONT = "Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace";
    internal const double DEFAULT_LINE_SPACING = 1.0;
    internal const double MIN_LINE_SPACING = 1.0;
    internal const double MAX_LINE_SPACING = 2.0;

    public static string FontFamily { get; private set; } = DEFAULT_FONT;

    public static double LineSpacing { get; private set; } = DEFAULT_LINE_SPACING;

    public static bool HighlightCurrentLine { get; private set; } = true;

    /// <summary>Spaces one Tab inserts (and Shift+Tab removes).</summary>
    public static int IndentSize { get; private set; } = NotPad.Core.AppConstants.EDITOR_INDENTATION_SIZE;

    /// <summary>Enter keeps the current line's indentation (and adds a level after an opening brace).</summary>
    public static bool AutoIndent { get; private set; } = true;

    /// <summary>Typing an opening bracket or quote adds its closer; typing the closer steps over it.</summary>
    public static bool AutoClose { get; private set; } = true;

    public static void SetIndent(int indentSize, bool autoIndent, bool autoClose = true)
    {
        IndentSize = Math.Clamp(indentSize, 1, 8);
        AutoIndent = autoIndent;
        AutoClose = autoClose;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static event EventHandler? Changed;

    public static void Set(string? fontFamily, double lineSpacing, bool highlightCurrentLine)
    {
        FontFamily = string.IsNullOrWhiteSpace(fontFamily) ? DEFAULT_FONT : fontFamily;
        LineSpacing = Math.Clamp(lineSpacing <= 0 ? DEFAULT_LINE_SPACING : lineSpacing, MIN_LINE_SPACING, MAX_LINE_SPACING);
        HighlightCurrentLine = highlightCurrentLine;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
