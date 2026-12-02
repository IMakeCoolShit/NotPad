using System.Text.RegularExpressions;

namespace NotPad.Core.Services;

/// <summary>
/// Guesses the programming language of pasted text, so a plain note that receives a block of code gets its colours.
/// Cheap pattern scoring, not a parser: it answers only when one language clearly wins, otherwise null.
/// </summary>
internal static partial class CodeLanguageDetector
{
    private const int MIN_LINES = 3;
    private const int MIN_SCORE = 3;
    private const int MAX_SAMPLE_CHARS = 20_000;

    private static readonly (string Id, Regex Pattern, int Weight)[] _rules =
    [
        ("csharp", CSharpStrong(), 3),
        ("csharp", CSharpWeak(), 1),
        ("javascript", JavaScriptStrong(), 2),
        ("javascript", JavaScriptWeak(), 1),
        ("typescript", TypeScriptStrong(), 3),
        ("python", PythonStrong(), 2),
        ("java", JavaStrong(), 3),
        ("cpp", CppStrong(), 3),
        ("go", GoStrong(), 3),
        ("rust", RustStrong(), 3),
        ("sql", SqlStrong(), 2),
        ("powershell", PowerShellStrong(), 3),
        ("shellscript", ShellStrong(), 3),
        ("css", CssStrong(), 2),
        ("yaml", YamlStrong(), 1)
    ];

    /// <summary>The language id for <paramref name="text"/>, or null when it does not clearly look like code.</summary>
    public static string? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var sample = text.Length > MAX_SAMPLE_CHARS ? text[..MAX_SAMPLE_CHARS] : text;
        var trimmed = sample.TrimStart();
        if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) && LooksLikeJson(sample))
        {
            return "json";
        }

        if (trimmed.StartsWith('<') && MarkupTag().IsMatch(trimmed))
        {
            return HtmlTag().IsMatch(sample) ? "html" : "xml";
        }

        if (sample.Split('\n').Length < MIN_LINES)
        {
            return null;
        }

        Dictionary<string, int> scores = new(StringComparer.Ordinal);
        foreach (var (id, pattern, weight) in _rules)
        {
            var hits = Math.Min(pattern.Matches(sample).Count, 5);
            if (hits > 0)
            {
                scores[id] = scores.GetValueOrDefault(id) + (hits * weight);
            }
        }

        // TypeScript is JavaScript with types: its own hits decide it.
        if (scores.TryGetValue("typescript", out var ts) && ts >= MIN_SCORE)
        {
            scores["typescript"] = ts + scores.GetValueOrDefault("javascript");
        }

        var ranked = scores.OrderByDescending(pair => pair.Value).ToList();
        if (ranked.Count == 0 || ranked[0].Value < MIN_SCORE)
        {
            return null;
        }

        // A tie is no answer: better plain text than the wrong colours.
        return ranked.Count > 1 && ranked[1].Value == ranked[0].Value ? null : ranked[0].Key;
    }

    private static bool LooksLikeJson(string text)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^\s*(using\s+[A-Z][\w.]*;|namespace\s+[\w.]+|(public|private|internal|protected)\s+(sealed\s+|static\s+|partial\s+|async\s+|override\s+)*(class|record|interface|enum|void|Task|string|int|bool|var)\b)|\bvar\s+\w+\s*=\s*new\b|=>\s*[^;]*;\s*$|\bawait\s+\w+.*Async\(", RegexOptions.Multiline)]
    private static partial Regex CSharpStrong();

    [GeneratedRegex(@"\b(string|int|bool|void)\s+\w+\s*[=(;]|\{\s*get;|\.ToList\(\)|Console\.Write", RegexOptions.Multiline)]
    private static partial Regex CSharpWeak();

    [GeneratedRegex(@"^\s*(const|let)\s+\w+\s*=|\bfunction\s*\w*\s*\(|=>\s*\{|\bconsole\.log\(|\brequire\(['""]|^\s*(import|export)\s+.*\bfrom\s+['""]|\bdocument\.\w+|\bmodule\.exports", RegexOptions.Multiline)]
    private static partial Regex JavaScriptStrong();

    [GeneratedRegex(@"===|!==|\bundefined\b|\bnull\b\s*;|;\s*$", RegexOptions.Multiline)]
    private static partial Regex JavaScriptWeak();

    [GeneratedRegex(@"^\s*(export\s+)?(interface|type)\s+\w+\s*[={<]|:\s*(string|number|boolean|any|void)\b[^:]|\bas\s+(string|number|const)\b", RegexOptions.Multiline)]
    private static partial Regex TypeScriptStrong();

    [GeneratedRegex(@"^\s*(def\s+\w+\(.*\)\s*(->\s*[\w\[\], ]+)?:|class\s+\w+(\(.*\))?:|from\s+[\w.]+\s+import\s|import\s+\w+$|if\s+__name__\s*==|elif\s.*:|print\()", RegexOptions.Multiline)]
    private static partial Regex PythonStrong();

    [GeneratedRegex(@"^\s*(package\s+[\w.]+;|import\s+java\.|public\s+static\s+void\s+main\s*\(String|System\.out\.print)", RegexOptions.Multiline)]
    private static partial Regex JavaStrong();

    [GeneratedRegex(@"^\s*#include\s*[<""]|\bstd::|\bcout\s*<<|^\s*template\s*<", RegexOptions.Multiline)]
    private static partial Regex CppStrong();

    [GeneratedRegex(@"^\s*(package\s+\w+$|func\s+(\(\w+\s+\*?\w+\)\s*)?\w+\(|import\s+\(|\w+\s*:=\s)", RegexOptions.Multiline)]
    private static partial Regex GoStrong();

    [GeneratedRegex(@"^\s*(fn\s+\w+|let\s+mut\s|impl\b|use\s+\w+::|pub\s+(fn|struct|enum)\b)|println!\(", RegexOptions.Multiline)]
    private static partial Regex RustStrong();

    [GeneratedRegex(@"^\s*(SELECT\s.+|INSERT\s+INTO|UPDATE\s+\w+\s+SET|DELETE\s+FROM|CREATE\s+(TABLE|INDEX|VIEW)|ALTER\s+TABLE)|\bFROM\s+\w+|\bWHERE\s+\w+", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SqlStrong();

    [GeneratedRegex(@"^\s*(param\s*\(|function\s+\w+-\w+)|\$\w+\s*=|\b(Get|Set|New|Remove|Write)-[A-Z]\w+|-eq\b|-ne\b", RegexOptions.Multiline)]
    private static partial Regex PowerShellStrong();

    [GeneratedRegex(@"^#!.*\b(bash|sh|zsh)\b|^\s*(if\s+\[|fi$|then$|done$|echo\s|export\s+\w+=)", RegexOptions.Multiline)]
    private static partial Regex ShellStrong();

    [GeneratedRegex(@"^\s*[.#]?[\w-]+(\s*[,>]\s*[.#]?[\w-]+)*\s*\{\s*$|^\s*[\w-]+\s*:\s*[^;]+;\s*$", RegexOptions.Multiline)]
    private static partial Regex CssStrong();

    [GeneratedRegex(@"^\s*[\w-]+:\s+\S.*$|^\s*-\s+[\w-]+:\s", RegexOptions.Multiline)]
    private static partial Regex YamlStrong();

    [GeneratedRegex(@"^<(!DOCTYPE|\?xml|[a-zA-Z][\w:-]*)[\s>/]")]
    private static partial Regex MarkupTag();

    [GeneratedRegex(@"<(html|head|body|div|span|script|p|a|ul|li|table)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();
}
