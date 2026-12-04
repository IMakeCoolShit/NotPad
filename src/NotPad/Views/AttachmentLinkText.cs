using Avalonia.Input;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>How attachment names travel in a drag, and how they are written into text as <c>[name]</c> links.</summary>
internal static class AttachmentLinkText
{
    /// <summary>The in-process format an attachment tile drags as: its display name.</summary>
    internal static readonly DataFormat<string> DragFormat =
        DataFormat.CreateStringApplicationFormat("NotPad.AttachmentName");

    /// <summary>The in-process format the same drag carries the attachment ids in, in the same order.</summary>
    internal static readonly DataFormat<string> IdDragFormat =
        DataFormat.CreateStringApplicationFormat("NotPad.AttachmentIds");

    /// <summary>Between display names (and ids) when several tiles are dragged at once.</summary>
    internal const string DRAG_NAME_SEPARATOR = "\n";

    private const string ID_FORMAT = "D";

    private const string LINK_OPEN = "[";
    private const string LINK_CLOSE = "]";
    private const string LINK_SEPARATOR = " ";

    /// <summary>The names as <c>[a] [b]</c>; with <paramref name="trailingSeparator"/>, followed by a space.</summary>
    internal static string FormatLinks(IEnumerable<string> names, bool trailingSeparator = false)
    {
        var links = string.Join(LINK_SEPARATOR, names.Select(name => LINK_OPEN + name + LINK_CLOSE));
        return trailingSeparator ? links + LINK_SEPARATOR : links;
    }

    /// <summary>
    /// The drag data for one or more tiles: their names in the attachment format and as text, and their ids, which the
    /// quick-note box uses to find each one even when two share a name.
    /// </summary>
    internal static DataTransfer CreateDragData(IReadOnlyList<AttachmentItemViewModel> items)
    {
        var payload = string.Join(DRAG_NAME_SEPARATOR, items.Select(item => item.DisplayName));
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DragFormat, payload));
        data.Add(DataTransferItem.Create(IdDragFormat, string.Join(DRAG_NAME_SEPARATOR, items.Select(item => item.Id.ToString(ID_FORMAT)))));
        data.Add(DataTransferItem.CreateText(payload));
        return data;
    }

    /// <summary>The attachment ids a drag carries, or an empty list when it is not an attachment drag.</summary>
    internal static List<Guid> ReadDraggedIds(DragEventArgs e)
    {
        var payload = e.DataTransfer.TryGetValue(IdDragFormat);
        if (string.IsNullOrEmpty(payload))
        {
            return [];
        }

        List<Guid> ids = [];
        foreach (var part in payload.Split(DRAG_NAME_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParseExact(part, ID_FORMAT, out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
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
