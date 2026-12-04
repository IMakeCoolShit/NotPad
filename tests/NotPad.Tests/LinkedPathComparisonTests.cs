using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Open tabs match linked paths by the same case rule as the store's lookup, per platform.</summary>
public sealed class LinkedPathComparisonTests
{
    [Fact]
    public void LinkedPaths_DifferingOnlyInCase_MatchOnWindowsOnly()
    {
        var lower = Path.Combine(Path.GetTempPath(), "notes.txt");
        var upper = Path.Combine(Path.GetTempPath(), "NOTES.txt");

        Assert.Equal(OperatingSystem.IsWindows(), string.Equals(lower, upper, MainWindowViewModel.LinkedPathComparison));
        Assert.True(string.Equals(lower, lower, MainWindowViewModel.LinkedPathComparison));
    }
}
