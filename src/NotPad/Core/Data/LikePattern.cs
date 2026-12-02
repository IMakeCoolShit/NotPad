namespace NotPad.Core.Data;

/// <summary>Builds the patterns the queries pass to <c>LIKE</c>.</summary>
internal static class LikePattern
{
    private const char LIKE_ESCAPE_CHAR = '\\';

    /// <summary>
    /// Escapes the three characters that are special inside a <c>LIKE</c> pattern, so a user searching for <c>100%</c> or
    /// <c>my_note</c> gets literal matches instead of wildcards. Paired with the backslash escape character the queries pass
    /// to <c>EF.Functions.Like</c>. The backslash is escaped first, or the backslashes added here would be escaped again.
    /// </summary>
    internal static string Escape(string term) => term
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", LIKE_ESCAPE_CHAR + "%", StringComparison.Ordinal)
        .Replace("_", LIKE_ESCAPE_CHAR + "_", StringComparison.Ordinal);
}
