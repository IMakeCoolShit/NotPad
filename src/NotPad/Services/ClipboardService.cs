using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using NotPad.Core;

namespace NotPad.Services;

/// <summary>The Avalonia 12 clipboard, wrapped so nothing else has to know its shape.</summary>
/// <remarks>
/// <para>
/// <b>The API here is verified against the real assembly, not against samples.</b> In Avalonia 12
/// <c>IClipboard</c> exposes only <c>ClearAsync</c>, <c>SetDataAsync</c>, <c>FlushAsync</c>,
/// <c>TryGetDataAsync</c> and <c>TryGetInProcessDataAsync</c>. Everything convenient —
/// <c>TryGetTextAsync</c>, <c>TryGetBitmapAsync</c>, <c>SetTextAsync</c> — lives in
/// <c>ClipboardExtensions</c>. The Avalonia 11 members this replaced do not exist.
/// </para>
/// <para>
/// The bitmap returned by <c>TryGetBitmapAsync</c> is owned by this method and disposed here.
/// Re-encoding it to PNG immediately is what lets that ownership be so short: the caller gets a
/// plain byte array with no framework lifetime attached to it, which is the only form the
/// attachment layer can accept anyway.
/// </para>
/// </remarks>
internal sealed class ClipboardService(Func<TopLevel?> topLevelProvider, ILogSink log) : IClipboardService
{
    /// <summary>Cached because a paste allocates nothing else, and this would be per-call otherwise.</summary>
    private static readonly PngBitmapEncoderOptions _pngOptions = new();

    public bool IsAvailable => topLevelProvider()?.Clipboard != null;

    public async Task<byte[]?> TryGetImagePngAsync()
    {
        var clipboard = topLevelProvider()?.Clipboard;
        if (clipboard == null)
        {
            log.Warn("ClipboardService - Paste image skipped because no top-level window owns a clipboard.");
            return null;
        }

        using var bitmap = await clipboard.TryGetBitmapAsync();
        if (bitmap == null)
        {
            return null;
        }

        using MemoryStream buffer = new();

        // PNG, explicitly: a screenshot pasted out of another tool must not acquire JPEG
        // artefacts that then read as part of the bug being reported. The quality-only overload
        // is obsolete in Avalonia 12; encoder options are the supported form.
        bitmap.Save(buffer, _pngOptions);
        return buffer.ToArray();
    }

    public async Task<IReadOnlyList<string>> TryGetFilePathsAsync()
    {
        var clipboard = topLevelProvider()?.Clipboard;
        if (clipboard == null)
        {
            log.Warn("ClipboardService - Paste files skipped because no top-level window owns a clipboard.");
            return [];
        }

        var items = await clipboard.TryGetFilesAsync();
        if (items == null)
        {
            return [];
        }

        List<string> paths = [];
        foreach (var item in items)
        {
            var path = item.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    public async Task<bool> SetFilesAsync(IReadOnlyList<string> paths)
    {
        var topLevel = topLevelProvider();
        var clipboard = topLevel?.Clipboard;
        var storage = topLevel?.StorageProvider;
        if (clipboard == null || storage == null)
        {
            log.Warn("ClipboardService - Copy files skipped because no top-level window owns a clipboard.");
            return false;
        }

        DataTransfer transfer = new();
        var added = 0;
        foreach (var path in paths)
        {
            var file = await storage.TryGetFileFromPathAsync(new Uri(path));
            if (file == null)
            {
                log.Warn($"ClipboardService - A staged file could not be handed to the clipboard. Path={path}");
                continue;
            }

            transfer.Add(DataTransferItem.CreateFile(file));
            added++;
        }

        if (added == 0)
        {
            return false;
        }

        await clipboard.SetDataAsync(transfer);
        return true;
    }

    public async Task<string?> TryGetTextAsync()
    {
        var clipboard = topLevelProvider()?.Clipboard;
        if (clipboard == null)
        {
            log.Warn("ClipboardService - Read text skipped because no top-level window owns a clipboard.");
            return null;
        }

        return await clipboard.TryGetTextAsync();
    }

    public async Task SetTextAsync(string text)
    {
        var clipboard = topLevelProvider()?.Clipboard;
        if (clipboard == null)
        {
            log.Warn("ClipboardService - Copy skipped because no top-level window owns a clipboard.");
            return;
        }

        await clipboard.SetTextAsync(text);
    }

    public async Task<bool> SetImageAsync(ReadOnlyMemory<byte> png)
    {
        var clipboard = topLevelProvider()?.Clipboard;
        if (clipboard == null)
        {
            log.Warn("ClipboardService - Copy image skipped because no top-level window owns a clipboard.");
            return false;
        }

        // A platform ("PNG") byte format so other applications recognise the picture on paste.
        DataTransfer transfer = new();
        transfer.Add(DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("PNG"), png.ToArray()));
        await clipboard.SetDataAsync(transfer);
        return true;
    }
}
