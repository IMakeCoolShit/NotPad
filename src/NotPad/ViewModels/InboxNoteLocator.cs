using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Services;

namespace NotPad.ViewModels;

/// <summary>Finds the "Inbox" note that quick capture appends to, creating it the first time it is needed.</summary>
/// <remarks>
/// <para>
/// The id is remembered in <c>app_meta</c>, so renaming the inbox keeps it the inbox. A remembered
/// note that was deleted, or bound to a file meanwhile, is replaced: an existing unbound note titled
/// "Inbox" is adopted before a new one is made.
/// </para>
/// <para>
/// Calls are serialised, so two jots committed at once cannot create two inboxes.
/// </para>
/// </remarks>
internal sealed class InboxNoteLocator(INoteService notes, INoteRepository rows, IAppMetaRepository appMeta, ILogSink log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid? _cached;

    /// <exception cref="DataStoreException">The store could not be read or written.</exception>
    public async Task<Guid> GetOrCreateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } cached && await IsUsableAsync(cached, cancellationToken))
            {
                return cached;
            }

            var stored = await appMeta.GetAsync(AppConstants.META_KEY_INBOX_NOTE_ID, cancellationToken);
            var hadStored = Guid.TryParse(stored, out var storedId);
            if (hadStored && await IsUsableAsync(storedId, cancellationToken))
            {
                _cached = storedId;
                return storedId;
            }

            var existing = await notes.FindByTitleAsync(AppConstants.INBOX_NOTE_TITLE, cancellationToken);
            Guid id;
            string how;
            if (existing != null && existing.LinkedFilePath == null)
            {
                id = existing.Id;
                how = "adopted";
            }
            else
            {
                var created = await notes.CreateWithContentAsync(AppConstants.INBOX_NOTE_TITLE, string.Empty, openTab: false, cancellationToken);
                id = created.Id;
                how = hadStored ? "replaced" : "created";
            }

            await appMeta.SetAsync(AppConstants.META_KEY_INBOX_NOTE_ID, id.ToString("D"), cancellationToken);
            log.Info($"InboxNoteLocator - inbox {how} - NoteId={id}");
            _cached = id;
            return id;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached id, so the next call checks the store again. Called after a write to the inbox failed.</summary>
    public void Forget() => _cached = null;

    public void Dispose() => _gate.Dispose();

    /// <summary>The note exists and is not bound to a file; zero characters means the body is not read.</summary>
    private async Task<bool> IsUsableAsync(Guid id, CancellationToken cancellationToken)
    {
        var source = await rows.GetTitleSourceAsync(id, 0, cancellationToken);
        return source is { LinkedFilePath: null };
    }
}
