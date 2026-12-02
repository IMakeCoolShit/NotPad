namespace NotPad.Views.Controls.Annotations;

/// <summary>The marks on one screenshot, in the order they were made, with undo and redo.</summary>
/// <remarks>
/// Undo pops the last mark onto a redo stack; a new mark empties that stack, which is the rule
/// every drawing program follows and the one that never surprises anyone.
/// </remarks>
internal sealed class AnnotationDocument
{
    private readonly List<Annotation> _items = [];
    private readonly Stack<Annotation> _redo = new();

    public event EventHandler? Changed;

    public IReadOnlyList<Annotation> Items => _items;

    public bool CanUndo => _items.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public void Add(Annotation annotation)
    {
        _items.Add(annotation);
        _redo.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Undo()
    {
        if (_items.Count == 0)
        {
            return;
        }

        var last = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        _redo.Push(last);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        _items.Add(_redo.Pop());
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        if (_items.Count == 0 && _redo.Count == 0)
        {
            return;
        }

        _items.Clear();
        _redo.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
