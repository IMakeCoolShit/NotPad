using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Entity Framework queries over the <c>attachments</c> table.</summary>
/// <remarks>
/// <para>
/// <b>Every list is bounded.</b> <see cref="ListForNoteAsync"/> used to argue that attachments per
/// note are self-limited by how many a person would add to one bug report, which is a hope rather
/// than a bound: a held-down paste shortcut, a script or a bulk import breaks it, and the panel
/// that renders the result does not virtualise. <see cref="ListAllFileNamesAsync"/> is the one
/// deliberate exception — it selects a single short column and its whole purpose is completeness,
/// because a keep-set missing one row would make the orphan sweep quarantine a live attachment.
/// </para>
/// <para>
/// Every method runs on a thread-pool thread through
/// <see cref="NotPadDbContextFactory.ExecuteAsync{T}"/>, which is where the provider exception is
/// translated as well.
/// </para>
/// </remarks>
internal sealed class AttachmentRepository(NotPadDbContextFactory connectionFactory) : IAttachmentRepository
{
    public Task<Attachment?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments
                .Where(attachment => attachment.Id == id)
                .Select(attachment => ToModel(attachment))
                .FirstOrDefaultAsync(token),
            cancellationToken);

    public Task<IReadOnlyList<Attachment>> ListForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<Attachment>>(
            async (context, token) =>
                await context.Attachments
                    .Where(attachment => attachment.NoteId == noteId)
                    .OrderBy(attachment => attachment.SortOrder)
                    .ThenBy(attachment => attachment.CreatedUtc)
                    .Take(AppConstants.MAX_ATTACHMENTS_PER_NOTE)
                    .Select(attachment => ToModel(attachment))
                    .ToListAsync(token),
            cancellationToken);

    public Task<IReadOnlyList<string>> ListFileNamesForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<string>>(
            async (context, token) =>
                await context.Attachments
                    .Where(attachment => attachment.NoteId == noteId)
                    .Select(attachment => attachment.FileName)
                    .ToListAsync(token),
            cancellationToken);

    public Task<IReadOnlySet<string>> ListAllFileNamesAsync(CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlySet<string>>(
            async (context, token) =>
            {
                // Ordinal, matching the filesystem comparison the sweep makes on Linux. A
                // case-insensitive set here would let two rows collide into one keep entry.
                return await context.Attachments
                    .Select(attachment => attachment.FileName)
                    .ToHashSetAsync(StringComparer.Ordinal, token);
            },
            cancellationToken);

    public Task<int> CountForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments.CountAsync(attachment => attachment.NoteId == noteId, token),
            cancellationToken);

    /// <summary>
    /// Inserts the row after its note's last attachment and tells <paramref name="attachment"/> the sort order it got.
    /// </summary>
    /// <remarks>
    /// The next sort order is taken from the table inside the insert's own write transaction rather than from a
    /// separate count. The count it replaced was a second round trip whose answer could be stale by the time it was
    /// used, so two adds that interleaved — trivially reachable with two instances — landed on the same sort order.
    /// SQLite takes the write lock when the transaction begins, so a second add waits for the first to commit and
    /// then reads its order.
    /// </remarks>
    public Task InsertAsync(Attachment attachment, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var lastSortOrder = await context.Attachments
                    .Where(stored => stored.NoteId == attachment.NoteId)
                    .MaxAsync(stored => (int?)stored.SortOrder, token);
                var sortOrder = (lastSortOrder ?? -1) + 1;

                context.Attachments.Add(ToEntity(attachment, sortOrder));
                await context.SaveChangesAsync(token);
                await transaction.CommitAsync(token);

                // The caller builds a tile from this object and would otherwise show 0.
                attachment.SortOrder = sortOrder;
            },
            cancellationToken);

    public Task RenameAsync(Guid id, string displayName, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments
                .Where(attachment => attachment.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(attachment => attachment.DisplayName, displayName), token),
            cancellationToken);

    public Task UpdateImageAsync(
        Guid id, string fileName, string contentType, long byteSize, int? width, int? height, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments
                .Where(attachment => attachment.Id == id)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(attachment => attachment.FileName, fileName)
                        .SetProperty(attachment => attachment.ContentType, contentType)
                        .SetProperty(attachment => attachment.ByteSize, byteSize)
                        .SetProperty(attachment => attachment.Width, width)
                        .SetProperty(attachment => attachment.Height, height)
                        .SetProperty(attachment => attachment.LinkedPath, (string?)null),
                    token),
            cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments.Where(attachment => attachment.Id == id).ExecuteDeleteAsync(token),
            cancellationToken);

    public Task DeleteForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Attachments.Where(attachment => attachment.NoteId == noteId).ExecuteDeleteAsync(token),
            cancellationToken);

    /// <summary>
    /// Maps a stored <c>kind</c> to the enum, refusing a value that is not one of its members.
    /// </summary>
    /// <remarks>
    /// The cast this replaced produced an out-of-range enum for a tampered or future-version row,
    /// which then silently missed every <c>switch</c> arm downstream and rendered as a blank tile
    /// with no explanation anywhere. Falling back to <see cref="AttachmentKind.Image"/> is the
    /// harmless reading: the worst it costs is a thumbnail attempt that fails and reports why.
    /// </remarks>
    private static AttachmentKind MapKind(int stored) => stored switch
    {
        (int)AttachmentKind.Image => AttachmentKind.Image,
        (int)AttachmentKind.Recording => AttachmentKind.Recording,
        (int)AttachmentKind.File => AttachmentKind.File,
        _ => AttachmentKind.Image
    };

    private static Attachment ToModel(AttachmentEntity entity) => new()
    {
        Id = entity.Id,
        NoteId = entity.NoteId,
        Kind = MapKind(entity.Kind),
        DisplayName = entity.DisplayName,
        FileName = entity.FileName,
        ContentType = entity.ContentType,
        ByteSize = entity.ByteSize,
        Width = entity.Width,
        Height = entity.Height,
        DurationMs = checked((int?)entity.DurationMs),
        SortOrder = entity.SortOrder,
        CreatedUtc = entity.CreatedUtc,
        LinkedPath = entity.LinkedPath
    };

    private static AttachmentEntity ToEntity(Attachment attachment, int sortOrder) => new()
    {
        Id = attachment.Id,
        NoteId = attachment.NoteId,
        Kind = (int)attachment.Kind,
        DisplayName = attachment.DisplayName,
        FileName = attachment.FileName,
        ContentType = attachment.ContentType,
        ByteSize = attachment.ByteSize,
        Width = attachment.Width,
        Height = attachment.Height,
        DurationMs = attachment.DurationMs,
        SortOrder = sortOrder,
        CreatedUtc = attachment.CreatedUtc,
        LinkedPath = attachment.LinkedPath
    };
}
