using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace NotPad.Core.Data.Ef;

/// <summary>The notes database as Entity Framework sees it: every table the application reads or writes, mapped onto the existing schema.</summary>
/// <remarks>
/// <para>
/// <b>The mapping matches the schema already on users' disks, column for column.</b> Ids are lowercase hyphenated TEXT and
/// timestamps are round-trip ("o") UTC TEXT, so they keep sorting and comparing exactly as before; EF's own defaults
/// (uppercase GUIDs, space-separated timestamps) would silently stop matching existing rows. The converters below are the
/// only place those formats are written.
/// </para>
/// <para>
/// One context per unit of work, created by <see cref="NotPadDbContextFactory"/>; never shared across threads.
/// </para>
/// </remarks>
internal sealed class NotPadDbContext(DbContextOptions<NotPadDbContext> options) : DbContext(options)
{
    private const string ROUND_TRIP_FORMAT = "o";
    private const string GUID_FORMAT = "D";

    /// <summary>Lowercase hyphenated TEXT, as every existing row stores its ids.</summary>
    internal static readonly ValueConverter<Guid, string> GuidToText = new(
        value => value.ToString(GUID_FORMAT),
        text => Guid.Parse(text));

    /// <summary>Round-trip UTC TEXT: fixed width, sorts chronologically, readable in any SQLite browser.</summary>
    internal static readonly ValueConverter<DateTime, string> UtcToText = new(
        value => value.ToUniversalTime().ToString(ROUND_TRIP_FORMAT, CultureInfo.InvariantCulture),
        text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime());

    public DbSet<AppMetaEntity> AppMeta => Set<AppMetaEntity>();

    public DbSet<NoteEntity> Notes => Set<NoteEntity>();

    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();

    public DbSet<QuickNoteEntity> QuickNotes => Set<QuickNoteEntity>();

    public DbSet<NoteVersionEntity> NoteVersions => Set<NoteVersionEntity>();

    public DbSet<SyncFileEntity> SyncFiles => Set<SyncFileEntity>();

    public DbSet<NoteFolderEntity> NoteFolders => Set<NoteFolderEntity>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Guid>().HaveConversion<GuidTextConverter>();
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcTextConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppMetaEntity>(entity =>
        {
            entity.ToTable("app_meta");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasColumnName("key");
            entity.Property(e => e.Value).HasColumnName("value");
        });

        modelBuilder.Entity<NoteEntity>(entity =>
        {
            entity.ToTable("notes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.Title).HasColumnName("title").UseCollation(NOCASE);
            entity.Property(e => e.Content).HasColumnName("content").HasDefaultValue(string.Empty);
            entity.Property(e => e.LanguageId).HasColumnName("language_id").HasDefaultValue(AppConstants.DEFAULT_LANGUAGE_ID);
            entity.Property(e => e.LinkedFilePath).HasColumnName("linked_file_path");
            entity.Property(e => e.EncodingName).HasColumnName("encoding_name").HasDefaultValue("utf-8");
            entity.Property(e => e.WordWrap).HasColumnName("word_wrap");
            entity.Property(e => e.IsOpen).HasColumnName("is_open");
            entity.Property(e => e.TabOrder).HasColumnName("tab_order");
            entity.Property(e => e.CaretOffset).HasColumnName("caret_offset");
            entity.Property(e => e.CreatedUtc).HasColumnName("created_utc");
            entity.Property(e => e.UpdatedUtc).HasColumnName("updated_utc");
            entity.Property(e => e.Folds).HasColumnName("folds");
            entity.Property(e => e.Formatting).HasColumnName("formatting");
            entity.Property(e => e.TitleIsAuto).HasColumnName("title_is_auto");
            entity.Property(e => e.FolderId).HasColumnName("folder_id");
            entity.Property(e => e.SpellCheck).HasColumnName("spell_check");
            entity.Property(e => e.LineFunctions).HasColumnName("line_functions");

            entity.HasIndex(e => e.UpdatedUtc).HasDatabaseName("ix_notes_updated").IsDescending();
            entity.HasIndex(e => new { e.IsOpen, e.TabOrder }).HasDatabaseName("ix_notes_open_tab");
            entity.HasIndex(e => e.Title).HasDatabaseName("ix_notes_title");
            entity.HasIndex(e => new { e.LinkedFilePath, e.Id }).HasDatabaseName("ix_notes_linked_file");
            entity.HasIndex(e => new { e.FolderId, e.UpdatedUtc }).HasDatabaseName("ix_notes_folder").IsDescending(false, true);
            entity.HasIndex(e => new { e.Id, e.Title, e.FolderId }).HasDatabaseName("ix_notes_sync_page");
        });

        modelBuilder.Entity<AttachmentEntity>(entity =>
        {
            entity.ToTable("attachments");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.NoteId).HasColumnName("note_id");
            entity.Property(e => e.Kind).HasColumnName("kind");
            entity.Property(e => e.DisplayName).HasColumnName("display_name");
            entity.Property(e => e.FileName).HasColumnName("file_name");
            entity.Property(e => e.ContentType).HasColumnName("content_type");
            entity.Property(e => e.ByteSize).HasColumnName("byte_size");
            entity.Property(e => e.Width).HasColumnName("width");
            entity.Property(e => e.Height).HasColumnName("height");
            entity.Property(e => e.DurationMs).HasColumnName("duration_ms");
            entity.Property(e => e.SortOrder).HasColumnName("sort_order");
            entity.Property(e => e.CreatedUtc).HasColumnName("created_utc");
            entity.Property(e => e.LinkedPath).HasColumnName("linked_path");

            entity.HasIndex(e => e.FileName).IsUnique();
            entity.HasIndex(e => new { e.NoteId, e.SortOrder, e.CreatedUtc }).HasDatabaseName("ix_attachments_note");
            entity.HasOne<NoteEntity>().WithMany().HasForeignKey(e => e.NoteId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<QuickNoteEntity>(entity =>
        {
            entity.ToTable("quick_notes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.NoteId).HasColumnName("note_id");
            entity.Property(e => e.Text).HasColumnName("text");
            entity.Property(e => e.CreatedUtc).HasColumnName("created_utc");
            entity.Property(e => e.IsPinned).HasColumnName("is_pinned");
            entity.Property(e => e.SortOrder).HasColumnName("sort_order");
            entity.Property(e => e.UpdatedUtc).HasColumnName("updated_utc");

            entity.HasIndex(e => new { e.NoteId, e.CreatedUtc }).HasDatabaseName("ix_quick_notes_note");
            entity.HasOne<NoteEntity>().WithMany().HasForeignKey(e => e.NoteId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NoteVersionEntity>(entity =>
        {
            entity.ToTable("note_versions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.NoteId).HasColumnName("note_id");
            entity.Property(e => e.Title).HasColumnName("title").UseCollation(NOCASE);
            entity.Property(e => e.CharCount).HasColumnName("char_count");
            entity.Property(e => e.Reason).HasColumnName("reason");
            entity.Property(e => e.CreatedUtc).HasColumnName("created_utc");

            // Last on purpose: SQLite reaches a column stored after a large value only by walking its overflow pages.
            entity.Property(e => e.Content).HasColumnName("content");
            entity.Property(e => e.LineFunctions).HasColumnName("line_functions");

            entity.HasIndex(e => new { e.NoteId, e.CreatedUtc }).HasDatabaseName("ix_note_versions_note").IsDescending(false, true);
            entity.HasOne<NoteEntity>().WithMany().HasForeignKey(e => e.NoteId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SyncFileEntity>(entity =>
        {
            // No foreign key to notes: the row must outlive a deleted note so its mirrored file can still be cleaned up.
            entity.ToTable("sync_files");
            entity.HasKey(e => new { e.NoteId, e.FolderKey });
            entity.Property(e => e.NoteId).HasColumnName("note_id");
            entity.Property(e => e.FolderKey).HasColumnName("folder_key");
            entity.Property(e => e.RelativePath).HasColumnName("relative_path");
            entity.Property(e => e.PathKey).HasColumnName("path_key");
            entity.Property(e => e.SyncedHash).HasColumnName("synced_hash");
            entity.Property(e => e.SyncedUpdatedUtc).HasColumnName("synced_updated_utc");
            entity.Property(e => e.FileLength).HasColumnName("file_length");
            entity.Property(e => e.FileMtimeUtc).HasColumnName("file_mtime_utc");
            entity.Property(e => e.Adopted).HasColumnName("adopted");

            entity.HasIndex(e => new { e.FolderKey, e.PathKey }).HasDatabaseName("ux_sync_files_path").IsUnique();
        });

        modelBuilder.Entity<NoteFolderEntity>(entity =>
        {
            entity.ToTable("note_folders");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.Name).HasColumnName("name").UseCollation(NOCASE);
            entity.Property(e => e.CreatedUtc).HasColumnName("created_utc");

            entity.HasIndex(e => e.Name).HasDatabaseName("ux_note_folders_name").IsUnique();
        });
    }

    /// <summary>SQLite's built-in case-insensitive (ASCII) collation.</summary>
    internal const string NOCASE = "NOCASE";

    /// <summary>The <see cref="GuidToText"/> conversion as a type, for the model conventions.</summary>
    private sealed class GuidTextConverter() : ValueConverter<Guid, string>(GuidToText.ConvertToProviderExpression, GuidToText.ConvertFromProviderExpression);

    /// <summary>The <see cref="UtcToText"/> conversion as a type, for the model conventions.</summary>
    private sealed class UtcTextConverter() : ValueConverter<DateTime, string>(UtcToText.ConvertToProviderExpression, UtcToText.ConvertFromProviderExpression);
}
