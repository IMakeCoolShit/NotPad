namespace NotPad.Services;

/// <summary>The only seam over the system clipboard.</summary>
/// <remarks>
/// <para>
/// <b>Exactly one implementation file in this codebase knows about Avalonia's data-transfer
/// API.</b> Avalonia 12 replaced <c>IClipboard.GetTextAsync</c>/<c>GetDataAsync</c> with an
/// <c>IAsyncDataTransfer</c> model plus extension methods, which means every clipboard sample
/// written for Avalonia 11 fails to compile. Confining that knowledge to one file means the next
/// framework change is a one-file edit rather than a search across the ViewModels.
/// </para>
/// <para>
/// The image side returns PNG bytes rather than a bitmap so that a paste can be handed straight
/// to <c>IAttachmentService.AddImageAsync</c> without the UI layer having to think about pixel
/// formats or bitmap ownership.
/// </para>
/// </remarks>
internal interface IClipboardService
{
    /// <summary>PNG bytes when the clipboard holds an image, otherwise null. Call on the UI thread.</summary>
    /// <remarks>
    /// An empty clipboard is null, not an exception: pressing paste with nothing to paste is a
    /// normal thing a person does and deserves an informational message at most.
    /// </remarks>
    public Task<byte[]?> TryGetImagePngAsync();

    /// <summary>Local paths of the files on the clipboard, or empty. Call on the UI thread.</summary>
    /// <remarks>Files copied from a file manager arrive here; anything without a local path is skipped.</remarks>
    public Task<IReadOnlyList<string>> TryGetFilePathsAsync();

    /// <summary>The clipboard's text, or null when it holds none or there is no clipboard. Call on the UI thread.</summary>
    public Task<string?> TryGetTextAsync();

    public Task SetTextAsync(string text);

    /// <summary>Puts PNG image bytes on the clipboard so a paste elsewhere yields the picture. False when unavailable.</summary>
    public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png);

    /// <summary>Puts local files on the clipboard, so a paste in a file manager copies them all.</summary>
    /// <returns>False when the clipboard or the storage provider is unavailable, or no path resolved.</returns>
    public Task<bool> SetFilesAsync(IReadOnlyList<string> paths);

    /// <summary>False when there is no top-level window, which disables the paste commands.</summary>
    public bool IsAvailable { get; }
}
