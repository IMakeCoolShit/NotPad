using NotPad.Core;
using NotPad.Core.Data;

namespace NotPad.Services;

/// <summary>
/// Where each note's fonts live: one app_meta value per note (<see cref="AppConstants.META_KEY_NOTE_FORMAT_PREFIX"/> plus
/// the id), beside the note row rather than in it, so text-only readers (sync, history, search) never see them. Wired once
/// at startup; without a store (tests, previews) fonts simply are not kept.
/// </summary>
internal static class NoteFormatStore
{
    private static IAppMetaRepository? _meta;

    public static void Configure(IAppMetaRepository meta) => _meta = meta;

    public static Task<string?> LoadAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        _meta == null ? Task.FromResult<string?>(null) : _meta.GetAsync(KeyOf(noteId), cancellationToken);

    /// <summary>Stores the encoded fonts, or removes the value when <paramref name="encoded"/> is null.</summary>
    public static Task SaveAsync(Guid noteId, string? encoded, CancellationToken cancellationToken = default) =>
        _meta == null ? Task.CompletedTask : _meta.SetAsync(KeyOf(noteId), encoded, cancellationToken);

    private static string KeyOf(Guid noteId) => AppConstants.META_KEY_NOTE_FORMAT_PREFIX + noteId.ToString("N");
}
