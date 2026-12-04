using System.Text;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The huge-file view model end to end: edit, save, search and replace against the file.</summary>
public sealed class LargeFileViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-vm-" + Guid.NewGuid().ToString("N"));

    public LargeFileViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class NullLog : ILogSink
    {
        public void Info(string message)
        {
        }

        public void Warn(string message)
        {
        }

        public void Error(string message, Exception? exception = null)
        {
        }
    }

    private string Write(string content)
    {
        var path = Path.Combine(_dir, "f.txt");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private async Task<LargeFileViewModel> OpenAsync(string content)
    {
        var vm = new LargeFileViewModel(Write(content), new NullLog());
        await vm.InitializeAsync();
        return vm;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FindBarReplaceAll_SmallFile_ReplacesEveryMatchAsync(bool matchCase)
    {
        using var vm = await OpenAsync("foo bar foo\nfoo\n");

        var replaced = await ((IEditorSearch)vm).ReplaceAllAsync(
            "foo", "baz", new FindOptions(matchCase, false, false), SearchScope.All, CancellationToken.None);

        Assert.Equal(3, replaced);
        Assert.Equal("baz bar baz\nbaz\n", File.ReadAllText(Path.Combine(_dir, "f.txt")));
    }

    [Fact]
    public async Task Initialises_WithTheFilesLinesAsync()
    {
        using var vm = await OpenAsync("one\ntwo\nthree\n");

        Assert.False(vm.IsIndexing);
        Assert.NotNull(vm.Document);
        Assert.Equal(3, (int)vm.Document!.LineCount);
        Assert.Equal("two", vm.ReadLine(1));
    }

    [Fact]
    public async Task Edit_ThenSave_WritesBackToTheSameFileAsync()
    {
        var path = Write("one\ntwo\nthree\n");
        using var vm = new LargeFileViewModel(path, new NullLog());
        await vm.InitializeAsync();

        vm.CommitLineEdit(1, "TWO");
        Assert.True(vm.IsModified);

        await vm.SaveAsync();

        Assert.False(vm.IsModified);
        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task SplitAndInsert_ThenSave_PersistNewLinesAsync()
    {
        var path = Write("hello world\nlast\n");
        using var vm = new LargeFileViewModel(path, new NullLog());
        await vm.InitializeAsync();

        vm.SplitLine(0, 5);
        vm.InsertLineBelow(2);
        vm.CommitLineEdit(3, "inserted");
        await vm.SaveAsync();

        Assert.Equal("hello\n world\nlast\ninserted\n", File.ReadAllText(path, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task FindNext_RaisesScrollToTheMatchingLineAsync()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < 5000; i++)
        {
            builder.Append("row ").Append(i).Append('\n');
        }

        builder.Insert(0, string.Empty);
        var lines = builder.ToString().Split('\n');
        lines[4000] = "the FINDME marker is here";
        using var vm = await OpenAsync(string.Join('\n', lines));

        long? scrolledLine = null;
        vm.ScrollToLineRequested += (line, _) => scrolledLine = line;

        vm.SearchQuery = "FINDME";
        await vm.FindNextCommand.ExecuteAsync(null);

        Assert.Equal(4000, scrolledLine);
    }

    [Fact]
    public async Task ReplaceAll_ChangesTheFileAndReindexesAsync()
    {
        var path = Write("id=cat\nid=cat\nid=dog\n");
        using var vm = new LargeFileViewModel(path, new NullLog());
        await vm.InitializeAsync();

        vm.SearchQuery = "cat";
        vm.ReplaceQuery = "fox";
        await vm.ReplaceAllCommand.ExecuteAsync(null);

        Assert.Equal("id=fox\nid=fox\nid=dog\n", File.ReadAllText(path, new UTF8Encoding(false)));
        Assert.Equal(3, (int)vm.Document!.LineCount);
        Assert.Equal("id=fox", vm.ReadLine(0));
    }

    [Fact]
    public async Task Search_IsBlockedWhileThereAreUnsavedEditsAsync()
    {
        using var vm = await OpenAsync("alpha\nbeta\nfindme\n");

        vm.CommitLineEdit(0, "ALPHA");   // now modified
        long? scrolled = null;
        vm.ScrollToLineRequested += (line, _) => scrolled = line;

        vm.SearchQuery = "findme";
        await vm.FindNextCommand.ExecuteAsync(null);

        Assert.Null(scrolled);
        Assert.Contains("Save your edits", vm.StatusText);
    }

    [Fact]
    public async Task LargeFileViewModel_SupportsPatterns_IsFalseAsync()
    {
        using var vm = await OpenAsync("alpha\nbeta\n");
        IEditorSearch search = vm;

        Assert.False(search.SupportsPatterns);
        Assert.Equal(1, await search.CountAsync("beta", new FindOptions(MatchCase: true, WholeWord: false, UseRegex: false), SearchScope.All, CancellationToken.None));
    }

    [Fact]
    public async Task LargeFileViewModel_PatternOptions_ThrowAsync()
    {
        using var vm = await OpenAsync("alpha\nbeta\n");
        IEditorSearch search = vm;
        var regex = new FindOptions(MatchCase: false, WholeWord: false, UseRegex: true);
        var wholeWord = new FindOptions(MatchCase: false, WholeWord: true, UseRegex: false);

        await Assert.ThrowsAsync<NotSupportedException>(async () => await search.FindAsync("b.*", 0, 0, true, regex, SearchScope.All, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await search.CountAsync("beta", wholeWord, SearchScope.All, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await search.ReplaceAllAsync("beta", "x", regex, SearchScope.All, CancellationToken.None));
    }
}
