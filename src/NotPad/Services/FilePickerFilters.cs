using Avalonia.Platform.Storage;
using NotPad.Core;

namespace NotPad.Services;

/// <summary>The file-type filters offered by the pickers, defined once.</summary>
/// <remarks>
/// <c>FilePickerFileType</c> is an Avalonia type, so it cannot live in the framework-free
/// <c>AppConstants</c>; the image list is still derived from
/// <see cref="AppConstants.AllowedImageExtensions"/>.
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

    /// <summary>What music can come from: audio files, and the sound of video files.</summary>
    internal static readonly IReadOnlyList<FilePickerFileType> ClipFiles =
    [
        new("Videos and pictures")
        {
            Patterns = ["*.mp4", "*.mov", "*.m4v", "*.mkv", "*.webm", "*.avi", "*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp"],
            MimeTypes = ["video/*", "image/*"]
        },
        AllFiles
    ];

    internal static readonly IReadOnlyList<FilePickerFileType> MusicFiles =
    [
        new("Music and videos")
        {
            Patterns = ["*.mp3", "*.m4a", "*.aac", "*.wav", "*.flac", "*.ogg", "*.opus", "*.wma", "*.mp4", "*.mov", "*.mkv", "*.webm"],
            MimeTypes = ["audio/*", "video/*"]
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
