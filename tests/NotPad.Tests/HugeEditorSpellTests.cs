using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Core.Spelling;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Spelling squiggles: only visible lines of an in-memory note are checked, links are left alone.</summary>
public sealed class HugeEditorSpellTests : IDisposable
{
    private const string MISSPELT = "wrold";
    private const int FAR_LINES = 2_000;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notpad-spellui-" + Guid.NewGuid().ToString("N"));

    public HugeEditorSpellTests() => Directory.CreateDirectory(_dir);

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

    /// <summary>A ready checker that flags only <see cref="MISSPELT"/> and records every word it is asked about.</summary>
    private sealed class FakeSpellChecker : ISpellChecker
    {
        public List<string> Queried { get; } = [];

        public bool IsReady => true;

#pragma warning disable CS0067 // never raised: the fake is ready from the start
        public event EventHandler? Changed;
#pragma warning restore CS0067

        public bool IsCorrect(ReadOnlySpan<char> word)
        {
            var text = new string(word);
            Queried.Add(text);
            return text != MISSPELT;
        }

        public Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["world"]);

        public Task<bool> AddToUserDictionaryAsync(string word, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public Task MisspeltWordInVisibleLine_IsQueriedAsync() =>
        RunAsync($"hello {MISSPELT}", (window, editor, _, spell) =>
        {
            Render(window);
            Assert.Contains("hello", spell.Queried);
            Assert.Contains(MISSPELT, spell.Queried);
        });

    [Fact]
    public Task OffscreenLines_AreNotQueriedAsync() =>
        RunAsync(string.Join('\n', Enumerable.Repeat("visible", 50)) + "\n" + string.Join('\n', Enumerable.Repeat("faraway", FAR_LINES)), (window, _, _, spell) =>
        {
            Render(window);
            Assert.Contains("visible", spell.Queried);
            Assert.DoesNotContain("faraway", spell.Queried);
        });

    [Fact]
    public Task HugeFile_NoSpellQueriesAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                var path = Path.Combine(_dir, "huge.txt");
                await File.WriteAllTextAsync(path, $"hello {MISSPELT}\n");
                using var model = LargeFileModel.Open(path);
                await model.BuildIndexAsync(null, CancellationToken.None);
                var document = new HugeTextDocument(model);

                HugeEditor editor = new();
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                try
                {
                    editor.SetDocument(document);
                    FakeSpellChecker spell = new();
                    editor.SetSpellChecker(spell);
                    Render(window);
                    Assert.Empty(spell.Queried);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task LinksAndUrls_AreNotQueriedAsync() =>
        RunAsync("go https://www.wrold.example/wrold see [[wrold page]] and [wrold.png] ok", (window, _, _, spell) =>
        {
            Render(window);
            Assert.Contains("ok", spell.Queried);
            Assert.Contains("go", spell.Queried);

            // The URL never reaches the checker.
            Assert.DoesNotContain("https", spell.Queried);
            Assert.DoesNotContain("www", spell.Queried);
        });

    [Fact]
    public Task ReplaceRange_IsOneUndoStepAsync() =>
        RunAsync($"hello {MISSPELT} again", (_, editor, document, _) =>
        {
            editor.ReplaceRange(0, 6, MISSPELT.Length, "world");

            Assert.Equal("hello world again", document.GetLine(0));
            Assert.Equal((0L, 11), editor.CaretPosition);

            document.Undo();
            Assert.Equal($"hello {MISSPELT} again", document.GetLine(0));
            Assert.False(document.CanUndo);
        });

    [Fact]
    public Task TryGetWordAt_ReturnsWordSpanAsync() =>
        RunAsync($"hello {MISSPELT}", (_, editor, _, _) =>
        {
            var point = PointFor(editor, 0, 8);
            Assert.True(editor.TryGetWordAt(point, out var line, out var start, out var length));
            Assert.Equal((0, 6, MISSPELT.Length), (line, start, length));

            Assert.False(editor.TryGetWordAt(PointFor(editor, 0, 5), out _, out _, out _));   // the space between words
        });

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
    }

    /// <summary>
    /// A point inside the character cell at (line 0, column): the first x the caret maths rounds to the next
    /// column is the middle of this cell.
    /// </summary>
    private static Point PointFor(HugeEditor editor, long line, int column)
    {
        for (var x = 1; x < 800; x++)
        {
            Point candidate = new(x, 5);
            if (editor.PositionFromPoint(candidate) == (line, column + 1))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"No point maps to line {line}, column {column}.");
    }

    private static Task RunAsync(string text, Action<Window, HugeEditor, InMemoryDocument, FakeSpellChecker> body) =>
        _session.Value.Dispatch(
            () =>
            {
                HugeEditor editor = new();
                InMemoryDocument document = new(text);
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                editor.SetDocument(document);
                FakeSpellChecker spell = new();
                editor.SetSpellChecker(spell);
                Dispatcher.UIThread.RunJobs();
                try
                {
                    body(window, editor, document, spell);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);
}
