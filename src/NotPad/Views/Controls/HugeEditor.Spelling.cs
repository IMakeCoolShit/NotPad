using Avalonia;
using Avalonia.Media;
using NotPad.Core;
using NotPad.Core.Spelling;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>The spelling squiggle: one wave every this many pixels, this high either side, this far below the baseline.</summary>
    private const double SQUIGGLE_PERIOD = 4;

    private const double SQUIGGLE_AMPLITUDE = 1.5;
    private const double SQUIGGLE_BELOW_BASELINE = 2;
    private const double SQUIGGLE_THICKNESS = 1;
    private ISpellChecker? _spell;
    private readonly EventHandler _spellChangedHandler;

    /// <summary>Misspelt-word spans per line text, most recently used first (text-keyed, so an edit is a miss).</summary>
    private readonly Dictionary<string, LinkedListNode<(string Text, WordSpan[] Misspelt)>> _spellCache = new(StringComparer.Ordinal);

    private readonly LinkedList<(string Text, WordSpan[] Misspelt)> _spellLru = new();
    private IPen? _spellPen;
    private IBrush? _spellPenBrush;

    /// <summary>
    /// Turns spelling squiggles on with <paramref name="checker"/>, or off with null. Only the visible lines of an
    /// in-memory document are checked (never a huge file), the first <see cref="AppConstants.MAX_SPELL_LINE_CHARS"/>
    /// chars of each, with results cached by line text.
    /// </summary>
    public void SetSpellChecker(ISpellChecker? checker)
    {
        if (ReferenceEquals(checker, _spell))
        {
            return;
        }

        if (_spell != null)
        {
            _spell.Changed -= _spellChangedHandler;
        }

        _spell = checker;
        if (_spell != null && VisualRoot != null)
        {
            _spell.Changed += _spellChangedHandler;
        }

        ClearSpellCache();
        InvalidateVisual();
    }

    /// <summary>
    /// The checkable word under <paramref name="point"/> (control coordinates), as a line and a span within it.
    /// False over the gutter, past the end of a line, or on a token spell check skips (a URL, an identifier).
    /// </summary>
    public bool TryGetWordAt(Point point, out int line, out int start, out int length)
    {
        line = start = length = 0;
        if (_document == null || _document.LineCount == 0 || point.X < _gutterWidth)
        {
            return false;
        }

        var (docLine, _) = PointToPosition(point);
        if (docLine > int.MaxValue)
        {
            return false;
        }

        var view = View(docLine);
        var text = view.Text;
        var rawCell = (point.X - _gutterWidth - TEXT_PADDING + _horizontalOffset) / _charWidth;
        var pointRow = RowWithinLine(Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1)), docLine);
        var column = rawCell < 0 ? -1 : ColumnInRow(view, pointRow, rawCell, floor: true);
        if (column < 0 || column >= text.Length)
        {
            return false;
        }

        foreach (var word in SpellingTokenizer.Scan(text, AppConstants.MAX_SPELL_LINE_CHARS))
        {
            if (column >= word.Start && column < word.Start + word.Length)
            {
                (line, start, length) = ((int)docLine, word.Start, word.Length);
                return true;
            }
        }

        return false;
    }

    /// <summary>Squiggles the misspelt words of one visible line, skipping any inside a web address or attachment link.</summary>
    private void DrawSpellingErrors(DrawingContext context, LineView view, double textLeft, double rowTop, double rowHeight, double baselineY)
    {
        var text = view.Text;
        var misspelt = MisspeltSpans(text);
        if (misspelt.Length == 0)
        {
            return;
        }

        var brush = this.ResolveBrush("SpellErrorBrush", Color.FromRgb(0xE5, 0x48, 0x4D));
        if (_spellPen == null || !ReferenceEquals(brush, _spellPenBrush))
        {
            _spellPenBrush = brush;
            _spellPen = new Pen(brush, SQUIGGLE_THICKNESS);
        }

        var links = LinkSpans(text);
        var waveY = rowTop + Math.Min(baselineY + SQUIGGLE_BELOW_BASELINE, rowHeight - SQUIGGLE_AMPLITUDE);
        foreach (var word in misspelt)
        {
            if (OverlapsAny(word, links))
            {
                continue;
            }

            var x0 = textLeft + CellOf(view, word.Start) * _charWidth;
            var x1 = textLeft + CellOf(view, word.Start + word.Length) * _charWidth;
            if (x1 < _gutterWidth || x0 > Bounds.Width)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (var figure = geometry.Open())
            {
                figure.BeginFigure(new Point(x0, waveY), isFilled: false);
                var up = true;
                for (var x = x0 + SQUIGGLE_PERIOD / 2; x <= x1 + 0.01; x += SQUIGGLE_PERIOD / 2)
                {
                    figure.LineTo(new Point(x, waveY + (up ? -SQUIGGLE_AMPLITUDE : SQUIGGLE_AMPLITUDE)));
                    up = !up;
                }

                figure.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, _spellPen, geometry);
        }
    }

    /// <summary>The misspelt words of a line, from the LRU cache or by asking the checker (and caching the answer).</summary>
    private WordSpan[] MisspeltSpans(string text)
    {
        // Key on at most the checked prefix: hashing a megabyte-long line every frame would cost more than the check.
        var key = text.Length <= AppConstants.MAX_SPELL_LINE_CHARS ? text : text[..AppConstants.MAX_SPELL_LINE_CHARS];
        if (_spellCache.TryGetValue(key, out var node))
        {
            _spellLru.Remove(node);
            _spellLru.AddFirst(node);
            return node.Value.Misspelt;
        }

        List<WordSpan>? misspelt = null;
        foreach (var word in SpellingTokenizer.Scan(key, AppConstants.MAX_SPELL_LINE_CHARS))
        {
            if (!_spell!.IsCorrect(key.AsSpan(word.Start, word.Length)))
            {
                (misspelt ??= []).Add(word);
            }
        }

        WordSpan[] result = misspelt == null ? [] : [.. misspelt];
        _spellCache[key] = _spellLru.AddFirst((key, result));
        if (_spellCache.Count > AppConstants.SPELL_LINE_CACHE_SIZE)
        {
            var oldest = _spellLru.Last!;
            _spellLru.RemoveLast();
            _spellCache.Remove(oldest.Value.Text);
        }

        return result;
    }

    /// <summary>Every web address and <c>[attachment]</c> on the line, as (start, length).</summary>
    private static List<(int Start, int Length)> LinkSpans(string text)
    {
        List<(int Start, int Length)> spans = [];
        if (text.Contains('.', StringComparison.Ordinal))
        {
            foreach (var (start, length, _) in WebLink.Scan(text))
            {
                spans.Add((start, length));
            }
        }

        if (text.Contains('[', StringComparison.Ordinal))
        {
            foreach (var (start, length, _) in AttachmentLink.Scan(text))
            {
                spans.Add((start, length));
            }
        }

        return spans;
    }

    private static bool OverlapsAny(WordSpan word, List<(int Start, int Length)> spans)
    {
        foreach (var (start, length) in spans)
        {
            if (word.Start < start + length && start < word.Start + word.Length)
            {
                return true;
            }
        }

        return false;
    }

    private void ClearSpellCache()
    {
        _spellCache.Clear();
        _spellLru.Clear();
    }
}
