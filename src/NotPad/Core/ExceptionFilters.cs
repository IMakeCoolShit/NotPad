namespace NotPad.Core;

/// <summary>Shared <c>catch ... when</c> predicates for the failures the app expects and handles.</summary>
internal static class ExceptionFilters
{
    /// <summary>True when a file-system call failed because of the disk, the path or permissions.</summary>
    internal static bool IsFileAccessFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    /// <summary>True when <see cref="System.Diagnostics.Process.Start()"/> could not launch the program.</summary>
    internal static bool IsProcessStartFailure(Exception exception) =>
        exception is System.ComponentModel.Win32Exception or InvalidOperationException;
}
