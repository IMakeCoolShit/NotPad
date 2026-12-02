using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>LINQ over <c>note_folders</c>, and the folder side of <c>notes.folder_id</c>.</summary>
/// <remarks>
/// <para>
/// <b>Deleting a folder never deletes a note.</b> The notes are unfiled and the folder row removed in one transaction,
/// so a crash leaves either both done or neither. Reads treat a <c>folder_id</c> naming no folder as unfiled anyway.
/// </para>
/// <para>
/// Name uniqueness is the <c>ux_note_folders_name</c> NOCASE index, not a read before the write, so two writers
/// racing on one name cannot both win.
/// </para>
/// </remarks>
internal sealed class NoteFolderRepository(NotPadDbContextFactory connectionFactory) : INoteFolderRepository
{
    public Task<IReadOnlyList<NoteFolder>> ListAsync(CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<NoteFolder>>(
            async (context, token) => await WithNoteCounts(
                    context,
                    context.NoteFolders
                        .OrderBy(folder => EF.Functions.Collate(folder.Name, NotPadDbContext.NOCASE))
                        .Take(AppConstants.MAX_FOLDERS))
                .ToListAsync(token),
            cancellationToken);

    public Task<NoteFolder?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => WithNoteCounts(context, context.NoteFolders.Where(folder => folder.Id == id)).FirstOrDefaultAsync(token),
            cancellationToken);

    public Task<FolderWriteOutcome> CreateAsync(Guid id, string name, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        NameTakenOnDuplicateAsync(connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // One transaction: the count and the insert are one fact, so two writers cannot both take the last slot.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                if (await context.NoteFolders.CountAsync(token) >= AppConstants.MAX_FOLDERS)
                {
                    return FolderWriteOutcome.LimitReached;
                }

                context.NoteFolders.Add(new NoteFolderEntity { Id = id, Name = name, CreatedUtc = nowUtc });

                // A taken name throws Duplicate out of the factory; disposing the transaction rolls it back.
                await context.SaveChangesAsync(token);

                await transaction.CommitAsync(token);
                return FolderWriteOutcome.Applied;
            },
            cancellationToken));

    public Task<FolderWriteOutcome> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default) =>
        NameTakenOnDuplicateAsync(connectionFactory.ExecuteAsync(
            async (context, token) => await context.NoteFolders
                .Where(folder => folder.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(folder => folder.Name, name), token) == 0
                ? FolderWriteOutcome.Missing
                : FolderWriteOutcome.Applied,
            cancellationToken));

    public Task<int> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var unfiled = await context.Notes
                    .Where(note => note.FolderId == id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(note => note.FolderId, (Guid?)null), token);

                await context.NoteFolders.Where(folder => folder.Id == id).ExecuteDeleteAsync(token);

                await transaction.CommitAsync(token);
                return unfiled;
            },
            cancellationToken);

    /// <summary>Maps the unique-name index's <see cref="DataStoreFailure.Duplicate"/> to <see cref="FolderWriteOutcome.NameTaken"/>. Any other failure propagates.</summary>
    private static async Task<FolderWriteOutcome> NameTakenOnDuplicateAsync(Task<FolderWriteOutcome> write)
    {
        try
        {
            return await write;
        }
        catch (DataStoreException exception) when (exception.Failure == DataStoreFailure.Duplicate)
        {
            return FolderWriteOutcome.NameTaken;
        }
    }

    /// <summary>Each folder with the number of notes filed in it, counted in the same statement.</summary>
    private static IQueryable<NoteFolder> WithNoteCounts(NotPadDbContext context, IQueryable<NoteFolderEntity> folders) =>
        folders.Select(folder => new NoteFolder(folder.Id, folder.Name, folder.CreatedUtc, context.Notes.Count(note => note.FolderId == folder.Id)));
}
