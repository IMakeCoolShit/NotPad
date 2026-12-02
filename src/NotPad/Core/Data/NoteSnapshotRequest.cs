using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Asks a body write to keep the row's previous text as a version, inside the same transaction.</summary>
/// <remarks>
/// <see cref="None"/> (an empty <see cref="VersionId"/>) runs no snapshot SQL at all. A throttled request
/// snapshots only when the newest version is not newer than <see cref="ThrottleCutoffUtc"/>; a forced one always
/// does. Either way the store skips an empty pre-image, one longer than <see cref="MaxChars"/>, and one equal to
/// the newest version, and keeps the newest <see cref="KeepPerNote"/> versions.
/// </remarks>
/// <param name="VersionId">Id of the version row to create.</param>
/// <param name="NowUtc">The version's timestamp.</param>
internal readonly record struct NoteSnapshotRequest(
    Guid VersionId,
    NoteVersionReason Reason,
    bool Force,
    DateTime NowUtc,
    DateTime ThrottleCutoffUtc,
    int MaxChars,
    int KeepPerNote)
{
    public static NoteSnapshotRequest None => default;

    public bool IsRequested => VersionId != Guid.Empty;
}
