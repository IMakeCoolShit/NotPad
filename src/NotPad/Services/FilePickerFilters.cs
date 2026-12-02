using Avalonia.Platform.Storage;
using NotPad.Core;

namespace NotPad.Services;

/// <summary>The file-type filters offered by the pickers, defined once.</summary>
/// <remarks>
/// <para>
/// This file exists because <c>FilePickerFileType</c> is an Avalonia type and therefore cannot
/// live in <c>AppConstants</c>, which is in the framework-free core. The extension lists are
/// still derived from <see cref="AppConstants.AllowedImageExtensions"/> where they overlap, so
/// there is one source of truth for what the application accepts.
/// </para>
/// <para>
/// Each list is built once and held <c>static readonly</c>: the pickers are opened from menu
/// commands and rebuilding the same three objects per keystroke-triggered dialog is pure waste.
/// </para>
/// </remarks>
internal static class FilePickerFilters
{
    /// <summary>The catch-all entry, last in every list so it is never the default choice.</summary>
    /// <remarks>Declared first because static field initialisers run in textual order.</remarks>
    internal static readonly FilePickerFileType AllFiles = new("All files") { Patterns = ["*"] };

    /// <summary>Everything the editor will open as text — which is anything at all.</summary>
    internal static readonly IReadOnlyList<FilePickerFileType> TextFiles =
    [
        new("Text and code files")
        {
            Patterns = ["*.txt", "*.md", "*.log", "*.json", "*.xml", "*.yml", "*.yaml", "*.csv", "*.ini", "*.cfg"],
            MimeTypes = ["text/plain"]
        },
        new("Source files")
        {
            Patterns =
            [
                "*.cs", "*.py", "*.js", "*.ts", "*.tsx", "*.jsx", "*.java", "*.c", "*.h", "*.cpp", "*.hpp",
                "*.go", "*.rs", "*.rb", "*.php", "*.sh", "*.ps1", "*.sql", "*.html", "*.css", "*.scss"
            ]
        },
        AllFiles
    ];

    /// <summary>Images the attachment importer accepts, plus recordings produced by this app.</summary>
    internal static readonly IReadOnlyList<FilePickerFileType> AttachmentFiles =
    [
        AllFiles,
        new("Images and recordings")
        {
            Patterns = [.. BuildImagePatterns(), $"*{AppConstants.RECORDING_EXTENSION}"]
        },
        new("Images")
        {
            Patterns = [.. BuildImagePatterns()],
            MimeTypes = ["image/*"]
        },
        new("NotPad recordings")
        {
            Patterns = [$"*{AppConstants.RECORDING_EXTENSION}"],
            MimeTypes = [AppConstants.RECORDING_CONTENT_TYPE]
        },
        AllFiles
    ];

    private static List<string> BuildImagePatterns()
    {
        List<string> patterns = [];
        foreach (var extension in AppConstants.AllowedImageExtensions)
        {
            patterns.Add($"*{extension}");
        }

        patterns.Sort(StringComparer.OrdinalIgnoreCase);
        return patterns;
    }
}
