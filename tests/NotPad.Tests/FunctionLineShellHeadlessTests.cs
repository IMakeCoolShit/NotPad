using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.ViewModels;
using NotPad.Views;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Line functions in the real shell: the column switch, the menus, autosave and Copy with Functions.</summary>
public sealed class FunctionLineShellHeadlessTests
{
    [Fact]
    public Task FunctionColumn_ShownByDefault_ViewMenuTogglesAndPersistsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            var editor = window.EditorHost.Editor;
            Assert.True(viewModel.ShowFunctionColumn);
            Assert.True(editor.IsFunctionColumnVisible);

            var item = Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is "Function Column");
            Assert.Equal(new KeyGesture(Key.E, KeyModifiers.Control | KeyModifiers.Shift), item.InputGesture);
            await viewModel.ToggleFunctionColumnCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewModel.ShowFunctionColumn);
            Assert.False(item.IsChecked);
            Assert.False(editor.IsFunctionColumnVisible);
            Assert.Equal("0", await services.AppMeta.GetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, CancellationToken.None));

            await viewModel.ToggleFunctionColumnCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.IsFunctionColumnVisible);
            Assert.Equal("1", await services.AppMeta.GetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, CancellationToken.None));
        });

    [Fact]
    public Task CtrlShiftE_TogglesTheColumn_FunctionsKeptAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            Assert.True(tab.TrySetLineFunction(1, "buy milk", LineFunction.None, LineFunction.ToDo));

            HeadlessShell.Press(window, PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            // The command is busy until its setting is saved; as with Line Numbers, a press while it runs is ignored.
            await HeadlessShell.SettleUntilAsync(() => !viewModel.ShowFunctionColumn && !viewModel.ToggleFunctionColumnCommand.IsRunning);

            Assert.False(window.EditorHost.Editor.IsFunctionColumnVisible);
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
            Assert.Equal("Plan\nbuy milk", tab.GetContentForSave());

            HeadlessShell.Press(window, PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            await HeadlessShell.SettleUntilAsync(() => viewModel.ShowFunctionColumn);
            Assert.True(window.EditorHost.Editor.IsFunctionColumnVisible);
        });

    [Fact]
    public Task ColumnHidden_CtrlEnter_ShowsTheHiddenColumnNoticeAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            await viewModel.ToggleFunctionColumnCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            window.EditorHost.Editor.MoveCaretTo(1, 0);
            viewModel.StatusBar.ClearMessage();

            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);

            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
            Assert.Equal(HugeEditor.FUNCTION_COLUMN_HIDDEN_MESSAGE, viewModel.StatusBar.WarningText);
        });

    [Fact]
    public Task EditMenu_LineFunctionItems_FollowTheTabAndSelectionAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            window.EditorHost.Editor.MoveCaretTo(1, 0);

            OpenEditMenu(window);
            Assert.False(EditMenuItem(window, "Copy with Functions").IsEnabled);
            Assert.True(EditMenuItem(window, "Toggle Todo").IsEnabled);
            Assert.True(EditMenuItem(window, "Convert Typed Checkboxes to Functions").IsEnabled);

            window.EditorHost.Editor.SetSelection(1, 0, 1, 3);
            OpenEditMenu(window);
            Assert.True(EditMenuItem(window, "Copy with Functions").IsEnabled);
        });

    [Fact]
    public Task InsertTextAtCaret_WithFunctions_OneUndoAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\n");
            window.EditorHost.Editor.MoveCaretTo(1, 0);
            var encoded = LineFunctionCodec.Encode(["## Todo", "call bank"], [LineFunction.None, LineFunction.ToDo]);

            ((IMainWindowView)window).InsertTextAtCaret("## Todo\ncall bank", encoded);

            Assert.Equal("Plan\n## Todo\ncall bank", tab.GetContentForSave());
            Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.ToDo], Enumerable.Range(0, 3).Select(line => tab.GetLineFunction(line)));
            tab.EditorDocument.Undo();
            Assert.Equal("Plan\n", tab.GetContentForSave());

            ((IMainWindowView)window).InsertTextAtCaret("plain", null);
            Assert.Equal("Plan\nplain", tab.GetContentForSave());
            Assert.Equal(LineFunction.None, tab.GetLineFunction(1));
        });

    [Fact]
    public Task ContextMenu_LineFunction_SetsSelectedLines_OneUndoAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\none\n\ntwo");
            window.EditorHost.Editor.SetSelection(1, 0, 3, 3);

            var lineFunction = Assert.Single(MenuItems(window.EditorHost), item => item.Header is NoteEditorView.LINE_FUNCTION_HEADER);
            var inProgress = Assert.Single(lineFunction.Items.OfType<MenuItem>(), item => item.Header is "In progress");
            inProgress.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal(
                [LineFunction.None, LineFunction.InProgress, LineFunction.None, LineFunction.InProgress],
                Enumerable.Range(0, 4).Select(line => tab.GetLineFunction(line)));

            tab.EditorDocument.Undo();
            Assert.All(Enumerable.Range(0, 4), line => Assert.Equal(LineFunction.None, tab.GetLineFunction(line)));
            Assert.Equal("Plan\none\n\ntwo", tab.GetContentForSave());
        });

    [Fact]
    public Task GutterMenu_SetsInForReviewAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nship it");
            window.EditorHost.Editor.MoveCaretTo(1, 0);

            var menu = window.EditorHost.BuildFunctionMenu();
            Assert.NotNull(menu);
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(["To do", "In progress", "In for review", "Done", "Comment", "Note", "None"], items.Select(item => item.Header));
            Assert.Equal([false, false, false, false, false, false, true], items.Select(item => item.IsChecked));

            items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal(LineFunction.InReview, tab.GetLineFunction(1));
            Assert.Equal("Plan\nship it", tab.GetContentForSave());
        });

    [Fact]
    public Task FunctionChange_Autosaves_SurvivesReopenAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nship it\nlater");
            var id = tab.Id;
            window.EditorHost.Editor.MoveCaretTo(2, 0);
            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(2));

            // Autosave, not an explicit flush: the stored row gains the functions on its own.
            await SettleUntilAsync(async () =>
                await services.NoteRows.GetAsync(id, CancellationToken.None) is { LineFunctions: not null } row
                && tab.HasEquivalentLineFunctions(row.LineFunctions));

            await viewModel.CloseTabCommand.ExecuteAsync(null);
            await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.All(open => open.Id != id));
            await viewModel.OpenNoteAsync(id);
            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Id == id);

            var reopened = viewModel.SelectedTab!;
            Assert.Equal("Plan\nship it\nlater", reopened.GetContentForSave());
            Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.ToDo], Enumerable.Range(0, 3).Select(line => reopened.GetLineFunction(line)));
        });

    [Fact]
    public Task EditMenu_ConvertTypedCheckboxes_ReportsCountAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\n- [ ] a\n- [x] b");
            var item = Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is "Convert Typed Checkboxes to Functions");

            item.Command!.Execute(item.CommandParameter);

            Assert.Equal("Plan\na\nb", tab.GetContentForSave());
            Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Done], Enumerable.Range(0, 3).Select(line => tab.GetLineFunction(line)));
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, NoteEditorView.CONVERTED_FORMAT, 2), viewModel.StatusBar.WarningText);

            item.Command!.Execute(item.CommandParameter);
            Assert.Equal(NoteEditorView.NOTHING_TO_CONVERT_MESSAGE, viewModel.StatusBar.WarningText);

            ((InMemoryDocument)tab.EditorDocument).InsertText(2, 1, "\n- [ ] c");
            item.Command!.Execute(item.CommandParameter);
            Assert.Equal(NoteEditorView.CONVERTED_ONE_MESSAGE, viewModel.StatusBar.WarningText);
        });

    [Fact]
    public Task ContextMenu_CopyWithFunctions_SitsAfterCopy_DisabledWithoutSelectionAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            window.EditorHost.Editor.MoveCaretTo(1, 0);

            var items = MenuItems(window.EditorHost);
            var copy = items.FindIndex(item => item.Header is "Copy");
            var copyWithFunctions = items[copy + 1];
            Assert.Equal(NoteEditorView.COPY_WITH_FUNCTIONS_HEADER, copyWithFunctions.Header);
            Assert.False(copyWithFunctions.IsEnabled);
            Assert.Null(copyWithFunctions.InputGesture);

            window.EditorHost.Editor.SetSelection(1, 0, 1, 3);
            Assert.True(Assert.Single(MenuItems(window.EditorHost), item => item.Header is NoteEditorView.COPY_WITH_FUNCTIONS_HEADER).IsEnabled);
        });

    [Fact]
    public Task EditMenu_CopyWithFunctions_ThenPasteInAnotherNote_RestoresFunctionsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var source = await OpenAsync(window, viewModel, services, "Source", "Source\nbuy milk\ncall bank");
            Assert.True(source.TrySetLineFunction(1, "buy milk", LineFunction.None, LineFunction.ToDo));
            Assert.True(source.TrySetLineFunction(2, "call bank", LineFunction.None, LineFunction.Done));
            await services.Clipboard.SetTextAsync("sentinel");
            window.EditorHost.Editor.SetSelection(1, 0, 2, 9);

            var item = Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is "Copy with Functions");
            item.Command!.Execute(item.CommandParameter);
            await SettleUntilAsync(async () => await services.Clipboard.TryGetTextAsync() != "sentinel");
            Assert.Equal("- [ ] buy milk\n- [x] call bank", await services.Clipboard.TryGetTextAsync());

            var target = await OpenAsync(window, viewModel, services, "Target", "Target\n");
            window.EditorHost.Editor.MoveCaretTo(1, 0);
            HeadlessShell.Press(window, PhysicalKey.V, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => target.EditorDocument.LineCount == 3);

            Assert.Equal("Target\nbuy milk\ncall bank", target.GetContentForSave());
            Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Done], Enumerable.Range(0, 3).Select(line => target.GetLineFunction(line)));

            target.EditorDocument.Undo();
            Assert.Equal("Target\n", target.GetContentForSave());
            Assert.Equal(LineFunction.None, target.GetLineFunction(1));
        });

    [Fact]
    public async Task HugeFile_LineFunctionAndCopyWithFunctions_DisabledAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-function-huge-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path);
        try
        {
            await HeadlessShell.RunAsync(async (window, viewModel, services) =>
            {
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                await HeadlessShell.PumpAsync(50);
                window.EditorHost.Editor.SetSelection(0, 0, 0, 5);

                var items = MenuItems(window.EditorHost);
                var lineFunction = Assert.Single(items, item => item.Header is NoteEditorView.LINE_FUNCTION_HEADER);
                var copyWithFunctions = Assert.Single(items, item => item.Header is NoteEditorView.COPY_WITH_FUNCTIONS_HEADER);
                Assert.False(lineFunction.IsEnabled);
                Assert.False(copyWithFunctions.IsEnabled);
                Assert.Equal(NoteEditorView.FUNCTIONS_UNAVAILABLE_TIP, ToolTip.GetTip(lineFunction));
                Assert.Equal(NoteEditorView.FUNCTIONS_UNAVAILABLE_TIP, ToolTip.GetTip(copyWithFunctions));
                Assert.False(window.EditorHost.Editor.IsFunctionColumnVisible);
                Assert.Null(window.EditorHost.BuildFunctionMenu());
                Assert.True(ToolTip.GetShowOnDisabled(lineFunction));
                Assert.True(ToolTip.GetShowOnDisabled(copyWithFunctions));

                OpenEditMenu(window);
                Assert.False(EditMenuItem(window, "Copy with Functions").IsEnabled);
                Assert.False(EditMenuItem(window, "Toggle Todo").IsEnabled);
                Assert.False(EditMenuItem(window, "Convert Typed Checkboxes to Functions").IsEnabled);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<NoteTabViewModel> OpenAsync(
        MainWindow window, MainWindowViewModel viewModel, AppServices services, string title, string content)
    {
        var note = await services.Notes.CreateWithContentAsync(title, content, openTab: false, CancellationToken.None);
        await viewModel.OpenNoteAsync(note.Id);
        await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Id == note.Id);
        await HeadlessShell.PumpAsync(50);
        window.EditorHost.Editor.Focus();
        Dispatcher.UIThread.RunJobs();
        return viewModel.SelectedTab!;
    }

    /// <summary>As <see cref="HeadlessShell.SettleUntilAsync"/>, for a condition that has to await.</summary>
    private static async Task SettleUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (await condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("The condition was not met in time.");
    }

    /// <summary>Raises the Edit menu's opening, as a click on it does, so its items take their enabled state.</summary>
    private static void OpenEditMenu(MainWindow window)
    {
        var edit = Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is "_Edit");
        edit.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, edit));
    }

    private static MenuItem EditMenuItem(MainWindow window, string header) =>
        Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is string text && text == header);

    private static List<MenuItem> MenuItems(NoteEditorView editorHost) =>
        [.. editorHost.BuildContextMenu(null)!.Items.OfType<MenuItem>()];

    /// <summary>Just past the size where a file opens in the huge-file editor; short lines so indexing is quick.</summary>
    private static async Task WriteLargeTextFileAsync(string path)
    {
        var line = new UTF8Encoding(false).GetBytes("a fairly ordinary log line for the huge-file editor\n");
        await using var stream = File.Create(path);
        long written = 0;
        while (written <= AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            await stream.WriteAsync(line);
            written += line.Length;
        }
    }
}
