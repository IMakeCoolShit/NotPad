namespace NotPad.Core.LargeFiles;

/// <summary>How the find bar matches its query: case, whole words only, and whether the query is a regular expression.</summary>
internal readonly record struct FindOptions(bool MatchCase, bool WholeWord, bool UseRegex)
{
    /// <summary>True when matching needs a <see cref="System.Text.RegularExpressions.Regex"/> rather than a plain substring scan.</summary>
    public bool IsPattern => WholeWord || UseRegex;
}
