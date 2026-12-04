namespace NotPad.Views.Controls;

/// <summary>What <see cref="HugeEditor.TextPasted"/> reports.</summary>
internal sealed class PastedTextEventArgs(string text, bool documentWasBlank) : EventArgs
{
    public string Text => text;

    public bool DocumentWasBlank => documentWasBlank;
}
