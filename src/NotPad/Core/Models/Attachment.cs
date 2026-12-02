namespace NotPad.Core.Models;

/// <summary>One screenshot, imported image or screen recording belonging to a note.</summary>
/// <remarks>
/// <para>
/// <see cref="DisplayName"/> and <see cref="FileName"/> are two different things and conflating
/// them is the bug this type is shaped to prevent. <see cref="DisplayName"/> is whatever the
/// user typed and is shown in the panel; <see cref="FileName"/> is the machine-generated
/// <c>{guid:N}{ext}</c> that names the bytes on disk. User text never reaches the filesystem.
/// </para>
/// </remarks>
internal sealed class Attachment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid NoteId { get; set; }

    public AttachmentKind Kind { get; set; }

    /// <summary>The user-facing label. Renaming an attachment changes only this.</summary>
    public string DisplayName { get; set; } = null!;

    /// <summary>The stored file name under <c>attachments/</c>. Machine-generated, never user input.</summary>
    public string FileName { get; set; } = null!;

    public string ContentType { get; set; } = null!;

    public long ByteSize { get; set; }

    /// <summary>Pixel width, or null when it could not be determined.</summary>
    public int? Width { get; set; }

    /// <summary>Pixel height, or null when it could not be determined.</summary>
    public int? Height { get; set; }

    /// <summary>Recording length in milliseconds. Null for images.</summary>
    public int? DurationMs { get; set; }

    public int SortOrder { get; set; }

    /// <summary>
    /// Absolute path of the original file when the attachment is a link to it rather than a copy.
    /// Null for everything stored under <c>attachments/</c>.
    /// </summary>
    /// <remarks>
    /// A dragged-in file stays where the user keeps it; only a pasted or imported one is copied.
    /// <see cref="FileName"/> is still populated so every name validator holds, but no bytes are
    /// ever written under it and deleting the attachment never touches the original.
    /// </remarks>
    public string? LinkedPath { get; set; }

    public DateTime CreatedUtc { get; set; }
}
