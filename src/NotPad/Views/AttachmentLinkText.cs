using Avalonia.Input;

namespace NotPad.Views;

/// <summary>How attachment names travel in a drag, and how they are written into text as <c>[name]</c> links.</summary>
internal static class AttachmentLinkText
{
    /// <summary>The in-process format an attachment tile drags as: its display name.</summary>
    internal static readonly DataFormat<string> DragFormat =
        DataFormat.CreateStringApplicationFormat("NotPad.AttachmentName");

    /// <summary>Between display names when several tiles are dragged at once.</summary>
    internal const string DRAG_NAME_SEPARATOR = "\n";

    private const string LINK_OPEN = "[";
    private const string LINK_CLOSE = "]";
    private const string LINK_SEPARATOR = " ";

    /// <summary>The names as <c>[a] [b]</c>; with <paramref name="trailingSeparator"/>, followed by a space.</summary>
    internal static string FormatLinks(IEnumerable<string> names, bool trailingSeparator = false)
    {
        var links = string.Join(LINK_SEPARATOR, names.Select(name => LINK_OPEN + name + LINK_CLOSE));
        return trailingSeparator ? links + LINK_SEPARATOR : links;
    }

    /// <summary>The drag data for one or more names: the attachment format, plus the same text for other targets.</summary>
    internal static DataTransfer CreateDragData(IEnumerable<string> names)
    {
        var payload = string.Join(DRAG_NAME_SEPARATOR, names);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DragFormat, payload));
        data.Add(DataTransferItem.CreateText(payload));
        return data;
    }

    /// <summary>The names an attachment drag carries, or an empty list when it is not one.</summary>
    internal static List<string> ReadDraggedNames(DragEventArgs e)
    {
        var payload = e.DataTransfer.TryGetValue(DragFormat);
        return string.IsNullOrEmpty(payload)
            ? []
            : [.. payload.Split(DRAG_NAME_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }
}
