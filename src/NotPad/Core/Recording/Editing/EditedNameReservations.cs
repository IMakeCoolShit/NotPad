namespace NotPad.Core.Recording.Editing;

/// <summary>
/// The "(edited)" names saves are writing under right now. Their tiles do not exist yet, so two editors saving at
/// once would otherwise both pick the same name.
/// </summary>
internal sealed class EditedNameReservations
{
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>
    /// Picks the first free edited name for <paramref name="originalDisplayName"/>, counting both
    /// <paramref name="existingNames"/> and the names already reserved, and holds it until the result is disposed.
    /// </summary>
    public EditedNameReservation Reserve(string originalDisplayName, IReadOnlyCollection<string> existingNames)
    {
        lock (_gate)
        {
            var name = RecordingEditService.EditedName(originalDisplayName, [.. existingNames, .. _reserved]);
            _reserved.Add(name);
            return new EditedNameReservation(name, this);
        }
    }

    /// <summary>
    /// Holds <paramref name="wantedName"/>, the name typed for the export, or the first numbered name after it
    /// ("Demo (2)") when a tile or a running save already has it, until the result is disposed.
    /// </summary>
    public EditedNameReservation ReserveAs(string wantedName, IReadOnlyCollection<string> existingNames)
    {
        lock (_gate)
        {
            var name = RecordingEditService.FreeName(wantedName, [.. existingNames, .. _reserved]);
            _reserved.Add(name);
            return new EditedNameReservation(name, this);
        }
    }

    internal void Release(string name)
    {
        lock (_gate)
        {
            _reserved.Remove(name);
        }
    }
}

/// <summary>One reserved name; disposing it lets the next save use the name again.</summary>
internal sealed class EditedNameReservation(string name, EditedNameReservations owner) : IDisposable
{
    private int _released;

    public string Name => name;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            owner.Release(name);
        }
    }
}
