using System.Globalization;
using System.Text.RegularExpressions;

namespace NotPad.Core.Notes;

/// <summary>Expands <c>{{variables}}</c> in a template's text.</summary>
/// <remarks>
/// <para>
/// Variables: <c>{{date}}</c>, <c>{{time}}</c>, <c>{{datetime}}</c>, <c>{{weekday}}</c>, <c>{{title}}</c> and
/// <c>{{clipboard}}</c>, case-insensitive, with optional spaces inside the braces. An unknown variable is left
/// exactly as written, so a template that talks about <c>{{handlebars}}</c> survives.
/// </para>
/// <para>
/// <b>One pass only.</b> Clipboard text containing <c>{{date}}</c> is inserted literally rather than expanded,
/// so pasting a template's own source never rewrites it.
/// </para>
/// </remarks>
internal static partial class TemplateExpander
{
    private const string DATE = "date";
    private const string TIME = "time";
    private const string DATE_TIME = "datetime";
    private const string WEEKDAY = "weekday";
    private const string TITLE = "title";
    private const string CLIPBOARD = "clipboard";

    [GeneratedRegex(@"\{\{\s*(?<name>[A-Za-z]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    public static string Expand(string template, TemplateContext context) =>
        Variable().Replace(template, match => Resolve(match.Groups["name"].Value, context) ?? match.Value);

    private static string? Resolve(string name, TemplateContext context)
    {
        var date = context.Now.ToString(AppConstants.TEMPLATE_DATE_FORMAT, CultureInfo.InvariantCulture);
        var time = context.Now.ToString(AppConstants.TEMPLATE_TIME_FORMAT, CultureInfo.InvariantCulture);

        return name switch
        {
            _ when Is(name, DATE) => date,
            _ when Is(name, TIME) => time,
            _ when Is(name, DATE_TIME) => $"{date} {time}",
            _ when Is(name, WEEKDAY) => context.Now.DayOfWeek.ToString(),
            _ when Is(name, TITLE) => context.Title,
            _ when Is(name, CLIPBOARD) => context.Clipboard ?? string.Empty,
            _ => null
        };
    }

    private static bool Is(string name, string variable) => string.Equals(name, variable, StringComparison.OrdinalIgnoreCase);
}
