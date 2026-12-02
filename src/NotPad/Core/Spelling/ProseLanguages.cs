namespace NotPad.Core.Spelling;

/// <summary>Which editor languages are prose, and so get spell check. Code languages never do.</summary>
internal static class ProseLanguages
{
    private const string MARKDOWN_LANGUAGE_ID = "markdown";

    /// <summary>True for plain text and Markdown.</summary>
    public static bool IsProse(string? languageId) =>
        string.Equals(languageId, AppConstants.DEFAULT_LANGUAGE_ID, StringComparison.OrdinalIgnoreCase)
        || string.Equals(languageId, MARKDOWN_LANGUAGE_ID, StringComparison.OrdinalIgnoreCase);
}
