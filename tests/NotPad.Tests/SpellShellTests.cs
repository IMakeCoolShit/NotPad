using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Xunit;

namespace NotPad.Tests;

/// <summary>Spelling in the real shell: the global switch, the per-note switch, and no checking for code.</summary>
public sealed class SpellShellTests
{
    [Fact]
    public Task GlobalToggleOff_RemovesSpellCheckerFromEditorAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            viewModel.IsSpellingEnabled = true;
            await HeadlessShell.SettleUntilAsync(() => window.EditorHost.ActiveSpellChecker != null);
            Assert.Same(services.Spelling, window.EditorHost.ActiveSpellChecker);

            viewModel.IsSpellingEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.EditorHost.ActiveSpellChecker);

            viewModel.IsSpellingEnabled = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(services.Spelling, window.EditorHost.ActiveSpellChecker);
        });

    [Fact]
    public Task ViewMenuCheckSpelling_PersistsPerNoteAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            viewModel.IsSpellingEnabled = true;
            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            Assert.True(tab.SpellCheck);

            // The View menu item is bound to this command.
            var item = window.GetLogicalDescendants().OfType<MenuItem>().Single(menu => Equals(menu.Header, "Check Spelling"));
            Assert.Same(viewModel.ToggleSpellCheckCommand, item.Command);

            await viewModel.ToggleSpellCheckCommand.ExecuteAsync(null);

            Assert.False(tab.SpellCheck);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.EditorHost.ActiveSpellChecker);
            Assert.False((await services.NoteRows.GetAsync(tab.Id, CancellationToken.None))?.SpellCheck);

            await viewModel.ToggleSpellCheckCommand.ExecuteAsync(null);

            Assert.True(tab.SpellCheck);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(services.Spelling, window.EditorHost.ActiveSpellChecker);
            Assert.True((await services.NoteRows.GetAsync(tab.Id, CancellationToken.None))?.SpellCheck);
        });

    [Fact]
    public Task CodeLanguageTab_HasNoSpellCheckerAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            viewModel.IsSpellingEnabled = true;
            await HeadlessShell.SettleUntilAsync(() => window.EditorHost.ActiveSpellChecker != null);
            Assert.True(viewModel.CanToggleSpellCheck);

            await viewModel.SetLanguageCommand.ExecuteAsync("csharp");
            Dispatcher.UIThread.RunJobs();

            Assert.Null(window.EditorHost.ActiveSpellChecker);
            Assert.False(viewModel.CanToggleSpellCheck);
        });
}
