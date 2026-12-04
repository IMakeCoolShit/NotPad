using Avalonia.Input;
using NotPad.Core.LargeFiles;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    private const string AUTO_OPENERS = "([{\"'`";
    private const string AUTO_CLOSERS = ")]}\"'`";

    /// <summary>How long a pause may be before the next keystroke starts a new undo step.</summary>
    private static readonly TimeSpan _typingPause = TimeSpan.FromSeconds(1.5);

    private TypingKind _typingKind;
    private long _typingLine = -1;
    private int _typingColumn = -1;
    private DateTime _typingAt;
    private char _typingLastChar;

    /// <summary>
    /// Auto-closing: an opener with a selection wraps it; an opener before blank or a closer gets its pair with the caret
    /// between; a closer typed in front of the same closer steps over it. Quotes pair only when not straight after a letter or
    /// digit, so "don't" stays as typed. True when it handled the keystroke.
    /// </summary>
    private bool TryAutoClose(string typed)
    {
        if (!NotPad.Services.EditorLook.AutoClose || !IsCodeLanguage || _document is not InMemoryDocument || typed.Length != 1)
        {
            return false;
        }

        var ch = typed[0];
        var text = CaretLineText;
        var next = _caretColumn < text.Length ? text[_caretColumn] : '\0';
        var previous = _caretColumn > 0 && _caretColumn <= text.Length ? text[_caretColumn - 1] : '\0';
        var isQuote = ch is '"' or '\'' or '`';

        // Step over a closer that is already there.
        if (!HasSelection && AUTO_CLOSERS.Contains(ch) && next == ch && (!isQuote || previous != '\\'))
        {
            MoveCaret((_caretLine, _caretColumn + 1), extend: false);
            return true;
        }

        var openIndex = AUTO_OPENERS.IndexOf(ch);
        if (openIndex < 0)
        {
            return false;
        }

        var close = AUTO_CLOSERS[openIndex];
        if (HasSelection)
        {
            var (startLine, startCol, endLine, endCol) = NormalisedSelection();
            if (startLine != endLine)
            {
                return false;   // a multi-line selection is replaced as usual
            }

            var selected = text.Substring(startCol, endCol - startCol);
            InsertText(ch + selected + close);
            _anchorLine = _caretLine;
            _anchorColumn = startCol + 1;
            _caretColumn = startCol + 1 + selected.Length;
            InvalidateVisual();
            return true;
        }

        if (isQuote && (char.IsLetterOrDigit(previous) || previous == ch))
        {
            return false;
        }

        if (next != '\0' && !char.IsWhiteSpace(next) && !AUTO_CLOSERS.Contains(next) && next != ',' && next != ';')
        {
            return false;
        }

        InsertText(string.Concat(ch, close));
        MoveCaret((_caretLine, _caretColumn - 1), extend: false);
        return true;
    }

    private enum TypingKind
    {
        None,
        Insert,
        Backspace
    }

    /// <summary>
    /// Before a keystroke edit: tells the document it is typing, and whether it continues the run before it (same kind, caret
    /// where the last keystroke left it, no long pause, and not a new word starting after a space).
    /// </summary>
    private void MarkTyping(TypingKind kind, string? text)
    {
        if (_document is not InMemoryDocument memory || HasSelection || (text != null && (text.Length != 1 || text[0] == '\n')))
        {
            _typingKind = TypingKind.None;
            return;
        }

        var continues = kind == _typingKind
            && _caretLine == _typingLine && _caretColumn == _typingColumn
            && DateTime.UtcNow - _typingAt < _typingPause
            && !(text != null && !char.IsWhiteSpace(text[0]) && char.IsWhiteSpace(_typingLastChar));
        memory.MarkNextEditAsTyping(continues);
    }

    private void NoteTyped(TypingKind kind, string? text)
    {
        (_document as InMemoryDocument)?.ClearTypingMark();
        _typingKind = kind;
        _typingLine = _caretLine;
        _typingColumn = _caretColumn;
        _typingAt = DateTime.UtcNow;
        _typingLastChar = text is { Length: > 0 } ? text[^1] : '\0';
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_document == null || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        // Enter and Tab are already handled in OnKeyDown; some backends also deliver them here as control
        // text, which would insert them a second time. Drop a purely-control-character text event.
        if (e.Text.All(char.IsControl))
        {
            e.Handled = true;
            return;
        }

        if (TryAutoClose(e.Text))
        {
            e.Handled = true;
            TextTyped?.Invoke(this, e.Text);
            return;
        }

        // A closing brace typed on a line of only spaces takes it back one indent level, to line up with its opener.
        if (NotPad.Services.EditorLook.AutoIndent && e.Text is "}" or "]" && !HasSelection && _caretColumn > 0)
        {
            var line = _document.GetLine(_caretLine);
            if (_caretColumn <= line.Length && line.AsSpan(0, _caretColumn).IndexOfAnyExcept(' ') < 0)
            {
                var size = NotPad.Services.EditorLook.IndentSize;
                _anchorLine = _caretLine;
                _anchorColumn = Math.Max(0, _caretColumn - 1 - ((_caretColumn - 1) % size));
            }
        }

        MarkTyping(TypingKind.Insert, e.Text);
        InsertText(e.Text);
        NoteTyped(TypingKind.Insert, e.Text);
        e.Handled = true;
        TextTyped?.Invoke(this, e.Text);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_document == null)
        {
            return;
        }

        // Ctrl, but NOT AltGr (= Ctrl+Alt): on European layouts AltGr composes characters (e.g. @, €), and
        // treating those as Ctrl shortcuts would swallow the keystroke and break text entry.
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.S when ctrl: SaveRequested?.Invoke(this, EventArgs.Empty); e.Handled = true; return;
            case Key.F when ctrl: SearchRequested?.Invoke(this, EventArgs.Empty); e.Handled = true; return;
            case Key.A when ctrl: SelectAll(); e.Handled = true; return;
            case Key.C when ctrl: _ = CopyAsync(cut: false); e.Handled = true; return;
            case Key.X when ctrl: _ = CopyAsync(cut: true); e.Handled = true; return;
            case Key.V when ctrl: _ = PasteAsync(); e.Handled = true; return;
            case Key.Z when ctrl && shift: UndoOrRedo(redo: true); e.Handled = true; return;   // Ctrl+Shift+Z redo (common alt)
            case Key.Z when ctrl: UndoOrRedo(redo: false); e.Handled = true; return;
            case Key.Y when ctrl: UndoOrRedo(redo: true); e.Handled = true; return;
        }

        switch (e.Key)
        {
            case Key.Left: MoveCaret(ctrl ? WordLeft() : (_caretLine, ColumnBefore(CaretLineText, _caretColumn)), shift, wrapLine: true); break;
            case Key.Right: MoveCaret(ctrl ? WordRight() : (_caretLine, ColumnAfter(CaretLineText, _caretColumn)), shift, wrapLine: true); break;
            case Key.Up when ctrl: ScrollLines(-1); break;
            case Key.Down when ctrl: ScrollLines(1); break;
            case Key.Up: MoveVertically(-1, shift); break;
            case Key.Down: MoveVertically(1, shift); break;
            case Key.Home: MoveCaret(ctrl ? (0L, 0) : (_caretLine, SmartHomeColumn()), shift); break;
            case Key.End: MoveCaret(ctrl ? (_document.LineCount - 1, _document.GetLineLength(_document.LineCount - 1)) : (_caretLine, _document.GetLineLength(_caretLine)), shift); break;
            case Key.PageUp: MoveVertically(-ViewportLines, shift); break;
            case Key.PageDown: MoveVertically(ViewportLines, shift); break;
            case Key.Back when ctrl && !HasSelection: DeleteTo(WordLeft()); break;
            case Key.Back:
                MarkTyping(TypingKind.Backspace, null);
                Backspace();
                NoteTyped(TypingKind.Backspace, null);
                break;
            case Key.Delete when shift && !ctrl: _ = CopyAsync(cut: true); break;
            case Key.Delete when ctrl && !HasSelection: DeleteTo(WordRight()); break;
            case Key.Delete: DeleteForward(); break;
            case Key.Insert when ctrl && !shift: _ = CopyAsync(cut: false); break;
            case Key.Insert when shift && !ctrl: _ = PasteAsync(); break;
            case Key.Escape when HasSelection: MoveCaret((_caretLine, _caretColumn), extend: false); break;
            case Key.Enter when !ctrl && !shift: InsertNewLine(); break;
            case Key.Enter: InsertText("\n"); break;
            case Key.Tab when shift: IndentSelection(outdent: true); break;
            case Key.Tab when SelectionSpansLines(): IndentSelection(outdent: false); break;
            case Key.Tab: InsertText(new string(' ', NotPad.Services.EditorLook.IndentSize - (_caretColumn % NotPad.Services.EditorLook.IndentSize))); break;
            default: return;
        }

        e.Handled = true;
    }
}
