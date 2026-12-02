using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>Which folders may be the sync folder, and that a resolved path never leaves it.</summary>
public sealed class SyncFolderValidatorTests : IDisposable
{
    private readonly TestEnvironment _environment = new();
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "notpad-sync-validator", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_outside))
        {
            Directory.Delete(_outside, recursive: true);
        }

        _environment.Dispose();
    }

    [Fact]
    public void Validate_RefusesTheDataFolderItsInsideAndItsParent()
    {
        var root = _environment.RootDirectory;

        Assert.Equal(SyncProblem.FolderInsideDataRoot, SyncFolderValidator.Validate(root, _environment.Paths, createIfMissing: true));
        Assert.Equal(SyncProblem.FolderInsideDataRoot, SyncFolderValidator.Validate(Path.Combine(root, "x"), _environment.Paths, createIfMissing: true));
        Assert.Equal(SyncProblem.FolderInsideDataRoot, SyncFolderValidator.Validate(Path.GetDirectoryName(root)!, _environment.Paths, createIfMissing: true));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(SyncProblem.FolderInsideDataRoot, SyncFolderValidator.Validate(root.ToUpperInvariant(), _environment.Paths, createIfMissing: true));
        }
    }

    [Fact]
    public void Validate_MissingFolder_IsCreatedOnlyWhenAsked()
    {
        Assert.Equal(SyncProblem.FolderMissing, SyncFolderValidator.Validate(_outside, _environment.Paths, createIfMissing: false));
        Assert.False(Directory.Exists(_outside));

        Assert.Equal(SyncProblem.None, SyncFolderValidator.Validate(_outside, _environment.Paths, createIfMissing: true));
        Assert.True(Directory.Exists(_outside));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_outside));
    }

    [Fact]
    public void Validate_BlankPath_IsDisabled() =>
        Assert.Equal(SyncProblem.Disabled, SyncFolderValidator.Validate("  ", _environment.Paths, createIfMissing: true));

    [Theory]
    [InlineData("a.md", true)]
    [InlineData("sub/a.md", true)]
    [InlineData("../a.md", false)]
    [InlineData("sub/../../a.md", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("", false)]
    public void ResolveInside_NeverLeavesTheRoot(string relative, bool inside)
    {
        var resolved = SyncFolderValidator.ResolveInside(_outside, relative);

        Assert.Equal(inside, resolved != null);
    }

    [Fact]
    public void ResolveInside_RejectsAbsolutePaths() =>
        Assert.Null(SyncFolderValidator.ResolveInside(_outside, Path.GetFullPath(Path.Combine(_outside, "..", "x.md"))));
}