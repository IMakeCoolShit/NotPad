using Avalonia.Media;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace NotPad.Views.Controls;

/// <summary>A coloured run within a line: characters [Start, Start+Length) drawn in <see cref="Color"/>.</summary>
internal readonly record struct SyntaxRun(int Start, int Length, Color Color);

/// <summary>
/// Tokenises visible lines with TextMate and returns coloured runs, so the huge-file editor highlights
/// code without ever tokenising the whole file. TextMate is stateful — a line's colours depend on how
/// the line before it ended (inside a string, a block comment, …) — so the tokeniser state is cached at
/// intervals and a bounded stretch above the viewport is re-scanned to seed it. A never-visited part of
/// a giant file falls back to that bounded look-back rather than scanning from the top.
/// </summary>
internal sealed class SyntaxHighlighter
{
    private const int STRIDE = 100;          // cache the tokeniser state at every this many lines
    private const int LOOKBACK = 400;        // lines re-scanned above the viewport when no state is cached
    private const int RUN_CACHE_LIMIT = 4000;

    private static readonly TimeSpan _tokenizeLimit = TimeSpan.FromMilliseconds(200);

    private readonly IGrammar _grammar;
    private readonly Theme _theme;
    private readonly Dictionary<int, Color> _colorById = [];
    private readonly Dictionary<long, IStateStack?> _stateAtCheckpoint = [];
    private readonly Dictionary<long, SyntaxRun[]> _runsByLine = [];
    private readonly Queue<long> _runOrder = new();

    private SyntaxHighlighter(IGrammar grammar, Theme theme)
    {
        _grammar = grammar;
        _theme = theme;
    }

    /// <summary>Builds a highlighter for a TextMate scope, or null when there is no grammar for it.</summary>
    public static SyntaxHighlighter? TryCreate(IRegistryOptions registryOptions, string? scopeName)
    {
        if (string.IsNullOrWhiteSpace(scopeName))
        {
            return null;
        }

        try
        {
            var registry = new Registry(registryOptions);
            var grammar = registry.LoadGrammar(scopeName);
            return grammar == null ? null : new SyntaxHighlighter(grammar, registry.GetTheme());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Drops cached tokens and states from <paramref name="fromLine"/> down, after an edit there.</summary>
    public void InvalidateFrom(long fromLine)
    {
        if (fromLine <= 0)
        {
            _stateAtCheckpoint.Clear();
            _runsByLine.Clear();
            _runOrder.Clear();
            return;
        }

        foreach (var key in _stateAtCheckpoint.Keys.Where(k => k >= fromLine).ToList())
        {
            _stateAtCheckpoint.Remove(key);
        }

        foreach (var key in _runsByLine.Keys.Where(k => k >= fromLine).ToList())
        {
            _runsByLine.Remove(key);
        }
    }

    /// <summary>
    /// Tokenises the lines [first, last] (seeded from a cached state or a bounded look-back) and caches
    /// their coloured runs. Call once per frame before reading runs for the visible lines.
    /// </summary>
    public void EnsureRange(long first, long last, Func<long, string> getLine)
    {
        var checkpoint = first / STRIDE * STRIDE;
        long from;
        IStateStack? state;
        if (_stateAtCheckpoint.TryGetValue(checkpoint, out var cached))
        {
            from = checkpoint;
            state = cached;
        }
        else
        {
            from = Math.Max(0, first - LOOKBACK);
            state = null;
        }

        for (var line = from; line <= last; line++)
        {
            if (line > 0 && line % STRIDE == 0)
            {
                _stateAtCheckpoint[line] = state;
            }

            var result = _grammar.TokenizeLine(getLine(line), state, _tokenizeLimit);
            state = result.RuleStack;

            if (line >= first && !_runsByLine.ContainsKey(line))
            {
                _runsByLine[line] = BuildRuns(result.Tokens, getLine(line).Length);
                _runOrder.Enqueue(line);
            }
        }

        while (_runOrder.Count > RUN_CACHE_LIMIT)
        {
            var evict = _runOrder.Dequeue();
            _runsByLine.Remove(evict);
        }
    }

    /// <summary>The cached coloured runs for a line, or empty if it was not in the last ensured range.</summary>
    public SyntaxRun[] Runs(long line) => _runsByLine.TryGetValue(line, out var runs) ? runs : [];

    private SyntaxRun[] BuildRuns(IToken[] tokens, int lineLength)
    {
        List<SyntaxRun> runs = [];
        foreach (var token in tokens)
        {
            var start = Math.Clamp(token.StartIndex, 0, lineLength);
            var end = Math.Clamp(token.EndIndex, start, lineLength);
            if (end <= start)
            {
                continue;
            }

            var foreground = 0;
            foreach (var rule in _theme.Match(token.Scopes))
            {
                if (rule.foreground > 0)
                {
                    foreground = rule.foreground;
                    break;
                }
            }

            if (foreground > 0)
            {
                runs.Add(new SyntaxRun(start, end - start, ColorFor(foreground)));
            }
        }

        return [.. runs];
    }

    private Color ColorFor(int id)
    {
        if (_colorById.TryGetValue(id, out var color))
        {
            return color;
        }

        var hex = _theme.GetColor(id);
        color = string.IsNullOrEmpty(hex) ? Colors.Gainsboro : ParseColor(hex);
        _colorById[id] = color;
        return color;
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            return Color.Parse(hex);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return Colors.Gainsboro;
        }
    }
}
