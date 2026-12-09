using Avalonia.Input;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The hand-drawn controls share one cursor of each kind for the app, rather than making their own each time one opens.</summary>
public sealed class StandardCursorsTests
{
    [Fact]
    public Task Get_TheSameKindTwice_GivesTheSameCursor_AndAnotherKindItsOwnAsync() =>
        TestHeadless.Session.Value.Dispatch(
            () =>
            {
                var hand = StandardCursors.Get(StandardCursorType.Hand);

                Assert.Same(hand, StandardCursors.Get(StandardCursorType.Hand));
                Assert.NotSame(hand, StandardCursors.Get(StandardCursorType.Cross));
            },
            CancellationToken.None);
}
