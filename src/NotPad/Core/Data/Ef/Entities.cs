namespace NotPad.Core.Data.Ef;

/// <summary>A row of <c>app_meta</c>: one key/value setting.</summary>
internal sealed class AppMetaEntity
{
    public string Key { get; set; } = string.Empty;

    public string? Value { get; set; }
}

/// <summary>A row of <c>notes</c>.</summary>
internal sealed class NoteEntity
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string LanguageId { get; set; } = AppConstants.DEFAULT_LANGUAGE_ID;

    public string? LinkedFilePath { get; set; }

    public string EncodingName { get; set; } = "utf-8";

    public bool WordWrap { get; set; }

    public bool IsOpen { get; set; } = true;

    public int TabOrder { get; set; }

    public int CaretOffset { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public string? Folds { get; set; }

    public string? Formatting { get; set; }

    public bool TitleIsAuto { get; set; }

    public Guid? FolderId { get; set; }

    public bool SpellCheck { get; set; } = true;

    public string? LineFunctions { get; set; }

    /// <summary>Last on purpose: SQLite reaches a column stored after a large body only by walking its overflow pages.</summary>
    public string Content { get; set; } = string.Empty;
}

/// <summary>A row of <c>attachments</c>.</summary>
internal sealed class AttachmentEntity
{
    public Guid Id { get; set; }

    public Guid NoteId { get; set; }

    public int Kind { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public long ByteSize { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public long? DurationMs { get; set; }

    public int SortOrder { get; set; }

    public DateTime CreatedUtc { get; set; }

    public string? LinkedPath { get; set; }
}

/// <summary>A row of <c>quick_notes</c>.</summary>
internal sealed class QuickNoteEntity
{
    public Guid Id { get; set; }

    public Guid NoteId { get; set; }

    public string Text { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    public bool IsPinned { get; set; }

    public int? SortOrder { get; set; }

    public DateTime? UpdatedUtc { get; set; }
}

/// <summary>A row of <c>note_versions</c>.</summary>
internal sealed class NoteVersionEntity
{
    public Guid Id { get; set; }

    public Guid NoteId { get; set; }

    public string Title { get; set; } = string.Empty;

    public int CharCount { get; set; }

    public int Reason { get; set; }

    public DateTime CreatedUtc { get; set; }

    public string Content { get; set; } = string.Empty;

    public string? LineFunctions { get; set; }
}

/// <summary>A row of <c>sync_files</c>: what folder sync last wrote for a note.</summary>
internal sealed class SyncFileEntity
{
    public Guid NoteId { get; set; }

    public string FolderKey { get; set; } = string.Empty;

    public string RelativePath { get; set; } = string.Empty;

    public string PathKey { get; set; } = string.Empty;

    public long SyncedHash { get; set; }

    public DateTime SyncedUpdatedUtc { get; set; }

    public long FileLength { get; set; }

    public DateTime FileMtimeUtc { get; set; }

    public bool Adopted { get; set; }
}

/// <summary>A row of <c>note_folders</c>.</summary>
internal sealed class NoteFolderEntity
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }
}
