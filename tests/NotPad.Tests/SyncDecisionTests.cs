using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>Every row of the three-way sync decision table.</summary>
public sealed class SyncDecisionTests
{
    private const long BASE = 1;
    private const long OTHER = 2;
    private const long THIRD = 3;

    [Theory]
    [InlineData(true, BASE, BASE, true, BASE, (int)SyncAction.UpToDate)]
    [InlineData(true, BASE, OTHER, true, BASE, (int)SyncAction.WriteOurs)]
    [InlineData(true, BASE, BASE, true, OTHER, (int)SyncAction.ImportTheirs)]
    [InlineData(true, BASE, OTHER, true, OTHER, (int)SyncAction.AdoptExisting)]
    [InlineData(true, BASE, OTHER, true, THIRD, (int)SyncAction.Conflict)]
    [InlineData(true, BASE, BASE, false, 0L, (int)SyncAction.RecreateFile)]
    [InlineData(true, BASE, OTHER, false, 0L, (int)SyncAction.RecreateFile)]
    [InlineData(false, 0L, OTHER, false, 0L, (int)SyncAction.CreateFile)]
    [InlineData(false, 0L, OTHER, true, OTHER, (int)SyncAction.AdoptExisting)]
    [InlineData(false, 0L, OTHER, true, THIRD, (int)SyncAction.CreateUnderNewName)]
    public void Decide_FollowsTheTable(bool hasState, long baseHash, long oursHash, bool fileExists, long theirsHash, int expected) =>
        Assert.Equal((SyncAction)expected, SyncDecision.Decide(hasState, baseHash, oursHash, fileExists, theirsHash));
}