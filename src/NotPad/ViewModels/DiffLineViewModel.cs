using System.Globalization;
using NotPad.Core.Notes;

namespace NotPad.ViewModels;

/// <summary>One row of the history diff: a line with its old and new numbers, or a gap standing for unchanged lines.</summary>
internal sealed class DiffLineViewModel
{
    private const string ADDED_MARKER = "+";
    private const string REMOVED_MARKER = "−";
    private const string SAME_MARKER = " ";

    private DiffLineViewModel(DiffKind kind, int? oldNumber, int? newNumber, string text, bool isGap)
    {
        Kind = kind;
        OldNumber = oldNumber;
        NewNumber = newNumber;
        Text = text;
        IsGap = isGap;
    }

    public DiffKind Kind { get; }

    public int? OldNumber { get; }

    public int? NewNumber { get; }

    public string OldNumberText => OldNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public string NewNumberText => NewNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public string Text { get; }

    /// <summary>True for the "… N unchanged lines" row that stands for a collapsed run.</summary>
    public bool IsGap { get; }

    public bool IsAdded => !IsGap && Kind == DiffKind.Added;

    public bool IsRemoved => !IsGap && Kind == DiffKind.Removed;

    public string Marker => IsGap ? SAME_MARKER : Kind switch
    {
        DiffKind.Added => ADDED_MARKER,
        DiffKind.Removed => REMOVED_MARKER,
        _ => SAME_MARKER
    };

    public static DiffLineViewModel From(DiffLine line) => new(line.Kind, line.OldLine, line.NewLine, line.Text, isGap: false);

    public static DiffLineViewModel Gap(int hiddenLines) => new(
        DiffKind.Same,
        null,
        null,
        string.Create(CultureInfo.InvariantCulture, $"… {hiddenLines:N0} unchanged lines"),
        isGap: true);
}
