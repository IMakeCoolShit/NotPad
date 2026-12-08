using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Adds or multiplies any number of terms into one ffmpeg expression that ffmpeg will take. ffmpeg refuses an
/// expression nested more than about a hundred levels deep, and <c>a+b+c…</c> is one level per term, so a busy edit
/// (hundreds of captions, muted stretches or close-ups) would not save. The terms go in small flat groups, and the
/// groups are added two halves at a time, so the depth grows with the logarithm of the count and never near the limit.
/// </summary>
internal static class FfmpegExpression
{
    /// <summary>How many terms are written side by side before they are split in halves: short edits stay as they read.</summary>
    internal const int FLAT_TERMS = 8;

    /// <summary>The terms added; "0" for none.</summary>
    public static string Sum(IReadOnlyList<string> terms) => Join(terms, '+', "0");

    /// <summary>The terms multiplied; "1" for none.</summary>
    public static string Product(IReadOnlyList<string> terms) => Join(terms, '*', "1");

    private static string Join(IReadOnlyList<string> terms, char operation, string empty)
    {
        if (terms.Count == 0)
        {
            return empty;
        }

        StringBuilder expression = new();
        Append(expression, terms, 0, terms.Count, operation);
        return expression.ToString();
    }

    /// <summary>Terms <paramref name="from"/> up to <paramref name="to"/>: side by side when few, else two halves in brackets.</summary>
    private static void Append(StringBuilder expression, IReadOnlyList<string> terms, int from, int to, char operation)
    {
        if (to - from <= FLAT_TERMS)
        {
            for (var index = from; index < to; index++)
            {
                if (index > from)
                {
                    expression.Append(operation);
                }

                expression.Append(terms[index]);
            }

            return;
        }

        var middle = (from + to) / 2;
        expression.Append('(');
        Append(expression, terms, from, middle, operation);
        expression.Append(')').Append(operation).Append('(');
        Append(expression, terms, middle, to, operation);
        expression.Append(')');
    }
}
