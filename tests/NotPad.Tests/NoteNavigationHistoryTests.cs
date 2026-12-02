using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The Back/Forward stacks: recording, stepping, dropping, forgetting and the bound.</summary>
public sealed class NoteNavigationHistoryTests
{
    private const int MAX_NAVIGATION_HISTORY = 50;

    private static readonly NoteHistoryEntry _a = new(Guid.NewGuid(), new EditorPlace(1, 2, 0));
    private static readonly NoteHistoryEntry _b = new(Guid.NewGuid(), new EditorPlace(3, 0, 1));
    private static readonly NoteHistoryEntry _c = new(Guid.NewGuid(), null);

    [Fact]
    public void Peek_Empty_ReturnsNull()
    {
        NoteNavigationHistory history = new();

        Assert.Null(history.Peek(back: true));
        Assert.Null(history.Peek(back: false));
    }

    [Fact]
    public void CanGoBack_CanGoForward_TrackStacks()
    {
        NoteNavigationHistory history = new();
        Assert.False(history.CanGoBack);
        Assert.False(history.CanGoForward);

        history.Record(_a);
        Assert.True(history.CanGoBack);
        Assert.False(history.CanGoForward);

        history.Step(back: true, _a, _b);
        Assert.False(history.CanGoBack);
        Assert.True(history.CanGoForward);
    }

    [Fact]
    public void Record_ClearsForward()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);
        history.Step(back: true, _a, _b);

        history.Record(_c);

        Assert.False(history.CanGoForward);
        Assert.Same(_c, history.Peek(back: true));
    }

    [Fact]
    public void Record_Over50_DropsOldest()
    {
        NoteNavigationHistory history = new();
        List<NoteHistoryEntry> entries = [.. Enumerable.Range(0, MAX_NAVIGATION_HISTORY + 1).Select(_ => new NoteHistoryEntry(Guid.NewGuid(), null))];
        foreach (var entry in entries)
        {
            history.Record(entry);
        }

        var popped = 0;
        while (history.Peek(back: true) is { } top)
        {
            history.Drop(back: true, top);
            popped++;
        }

        Assert.Equal(MAX_NAVIGATION_HISTORY, popped);
    }

    [Fact]
    public void Step_Back_PushesCurrentOntoForward()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);

        history.Step(back: true, _a, _b);

        Assert.Same(_b, history.Peek(back: false));
        Assert.Null(history.Peek(back: true));
    }

    [Fact]
    public void Step_Forward_PushesCurrentOntoBack()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);
        history.Step(back: true, _a, _b);

        history.Step(back: false, _b, _a);

        Assert.Same(_a, history.Peek(back: true));
        Assert.Null(history.Peek(back: false));
    }

    [Fact]
    public void Step_NullCurrent_PushesNothing()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);

        history.Step(back: true, _a, null);

        Assert.False(history.CanGoBack);
        Assert.False(history.CanGoForward);
    }

    [Fact]
    public void Drop_RemovesOnlyThatEntry()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);
        history.Record(_b);
        history.Record(_a with { });

        history.Drop(back: true, history.Peek(back: true)!);

        Assert.Same(_b, history.Peek(back: true));
        history.Drop(back: true, _b);
        Assert.Same(_a, history.Peek(back: true));
    }

    [Fact]
    public void Forget_RemovesFromBothStacks()
    {
        NoteNavigationHistory history = new();
        history.Record(_a);
        history.Record(_b);
        history.Step(back: true, _b, _a with { Place = null });

        history.Forget(_a.NoteId);

        Assert.False(history.CanGoBack);
        Assert.False(history.CanGoForward);
    }

    [Fact]
    public void Forget_JoiningTwoEntriesForOneNote_KeepsOnlyTheNewer()
    {
        NoteNavigationHistory history = new();
        var aLater = _a with { Place = new EditorPlace(9, 0, 5) };
        history.Record(_a);
        history.Record(_b);
        history.Record(aLater);

        history.Forget(_b.NoteId);

        Assert.Same(aLater, history.Peek(back: true));
        history.Drop(back: true, aLater);
        Assert.False(history.CanGoBack);
    }

    [Fact]
    public void Forget_KeepsSameNoteEntriesThatWereAlreadyAdjacent()
    {
        NoteNavigationHistory history = new();
        var aLater = _a with { Place = new EditorPlace(9, 0, 5) };
        history.Record(_a);
        history.Record(aLater);
        history.Record(_c);

        history.Forget(_c.NoteId);

        history.Drop(back: true, aLater);
        Assert.Same(_a, history.Peek(back: true));
    }
}
