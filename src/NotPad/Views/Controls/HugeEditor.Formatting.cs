using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>
    /// The font where the caret is, for the toolbar: with a selection, its first character's; without, what typing here
    /// would use. Default (both parts null) for the editor's own font or a document that cannot hold fonts.
    /// </summary>
    public FontSpec FontAtCaret()
    {
        if (_document is not InMemoryDocument memory)
        {
            return default;
        }

        var (startLine, startColumn, _, _) = NormalisedSelection();
        if (memory.GetFormat(startLine) is not { } format)
        {
            return default;
        }

        return HasSelection && startColumn < memory.GetLineLength(startLine)
            ? format.At(startColumn)
            : (LineFormats.Inherit(format, startColumn) ?? default).Over(format.Line);
    }

    /// <summary>True when the shown document can hold fonts (a note, not a huge file).</summary>
    public bool CanFormat => _document is InMemoryDocument;

    /// <summary>
    /// Sets <paramref name="font"/>'s parts (null parts stay as they are) on the selection, or without one on the caret's
    /// whole line, as one undo step. Lines the selection covers end to end get it as their line font, so text typed on them
    /// later has it too. False when nothing changed.
    /// </summary>
    public bool ApplyFont(FontSpec font) => ChangeFonts(
        (format, length) => LineFormats.ApplyLine(format, font, length),
        (format, from, to, length) => LineFormats.ApplyRange(format, from, to, font, length));

    /// <summary>Takes the fonts off the selection, or without one off the caret's whole line, as one undo step.</summary>
    public bool ClearFont() => ChangeFonts(
        (_, _) => null,
        LineFormats.ClearRange);

    private bool ChangeFonts(
        Func<LineFormat?, int, LineFormat?> wholeLine,
        Func<LineFormat?, int, int, int, LineFormat?> range)
    {
        if (_document is not InMemoryDocument memory)
        {
            return false;
        }

        var (startLine, startColumn, endLine, endColumn) = NormalisedSelection();
        if (!HasSelection)
        {
            endLine = startLine;
        }
        else if (endLine > startLine && endColumn == 0)
        {
            endLine--;   // a selection ending at column 0 leaves that line out
            endColumn = memory.GetLineLength(endLine);
        }

        var formats = new LineFormat?[endLine - startLine + 1];
        for (var line = startLine; line <= endLine; line++)
        {
            var length = memory.GetLineLength(line);
            var from = HasSelection && line == startLine ? startColumn : 0;
            var to = HasSelection && line == endLine ? endColumn : length;
            var old = memory.GetFormat(line);
            formats[line - startLine] = from == 0 && to == length ? wholeLine(old, length) : range(old, from, to, length);
        }

        if (!memory.SetFormats(startLine, formats))
        {
            return false;
        }

        _rowPrefix = null;
        EnsureCaretVisible();
        InvalidateVisual();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
