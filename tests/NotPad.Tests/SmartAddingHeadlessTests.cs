using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.Core.Notes;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Adding todos in the real shell: Ctrl+Enter, Toggle Todo, the line-function menu and the Todos panel's box.</summary>
public sealed class SmartAddingHeadlessTests
{
    [Fact]
    public Task CtrlEnter_CyclesTheFunction_TextUnchanged_UndoRevertsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            window.EditorHost.Editor.MoveCaretTo(1, 3);

            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
            Assert.Equal("Plan\nbuy milk", tab.GetContentForSave());

            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);
            Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));

            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);
            Assert.Equal(LineFunction.None, tab.GetLineFunction(1));
            Assert.Equal("Plan\nbuy milk", tab.GetContentForSave());

            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
            Assert.Equal((1L, 3), window.EditorHost.Editor.CaretPosition);
        });

    [Fact]
    public Task EditMenu_ToggleTodo_CyclesAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\nbuy milk");
            window.EditorHost.Editor.MoveCaretTo(1, 0);

            var item = Assert.Single(window.GetLogicalDescendants().OfType<MenuItem>(), menu => menu.Header is "Toggle Todo");
            Assert.Equal("ToggleTodo", item.CommandParameter);
            Assert.Equal(new KeyGesture(Key.Enter, KeyModifiers.Control), item.InputGesture);
            item.Command!.Execute(item.CommandParameter);

            Assert.Equal("buy milk", tab.EditorDocument.GetLine(1));
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
        });

    [Fact]
    public Task ContextMenu_HasLineFunctionSubmenuAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan\ndone soon");
            Assert.True(tab.TrySetLineFunction(1, "done soon", LineFunction.None, LineFunction.InReview));
            var editorHost = window.EditorHost;
            editorHost.Editor.MoveCaretTo(1, 3);

            var items = MenuItems(editorHost);
            var lineFunction = Assert.Single(items, item => item.Header is NoteEditorView.LINE_FUNCTION_HEADER);
            Assert.True(lineFunction.IsEnabled);
            Assert.DoesNotContain(items, item => item.Header is "Link to Note..." or "Copy Link to Selection");

            var functions = lineFunction.Items.OfType<MenuItem>().ToList();
            Assert.Equal(["To do", "In progress", "In for review", "Done", "Comment", "Note", "None"], functions.Select(item => item.Header));
            Assert.Single(lineFunction.Items.OfType<Separator>());
            Assert.Equal([false, false, true, false, false, false, false], functions.Select(item => item.IsChecked));

            functions[3].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
            Assert.Equal("Plan\ndone soon", tab.GetContentForSave());
        });

    [Fact]
    public Task TodosPanel_AddBox_AddsToCurrentNoteAndListsItAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var tab = await OpenAsync(window, viewModel, services, "Plan", "Plan");
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;
            await HeadlessShell.SettleUntilAsync(() => todos.IsActive && todos.CanAddTodo);
            var box = await FindAsync<TextBox>(window, "NewTodoBox");
            Assert.True(box.IsEnabled);

            box.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyTextInput("ring the bank");
            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal("ring the bank", tab.EditorDocument.GetLine(1));
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
            Assert.Equal(string.Empty, box.Text ?? string.Empty);
            Assert.Equal("ring the bank", Assert.Single(todos.AllItems).Text);
            Assert.True(HeadlessShell.IsFocused(window, "NewTodoBox"));

            window.KeyTextInput("second");
            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(2, todos.AllItems.Count);
        });

    [Fact]
    public async Task CtrlEnter_OnHugeFile_InsertsALineBreakAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-ctrlenter-huge-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path);
        try
        {
            await HeadlessShell.RunAsync(async (window, viewModel, services) =>
            {
                await OpenAsync(window, viewModel, services, "Plan", "Plan\n");
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                await HeadlessShell.PumpAsync(50);
                var document = viewModel.SelectedTab!.HugeFile!.Document!;
                window.EditorHost.Editor.Focus();
                window.EditorHost.Editor.MoveCaretTo(0, 0);
                Dispatcher.UIThread.RunJobs();
                var lines = document.LineCount;

                HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.Control);

                await HeadlessShell.SettleUntilAsync(() => document.LineCount == lines + 1);
                Assert.Equal(string.Empty, document.GetLine(0));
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

    private static List<MenuItem> MenuItems(NoteEditorView editorHost) =>
        [.. editorHost.BuildContextMenu(null)!.Items.OfType<MenuItem>()];

    private static async Task<T> FindAsync<T>(Window window, string name)
        where T : Control
    {
        T? found = null;
        await HeadlessShell.SettleUntilAsync(() =>
        {
            found = window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
            return found != null;
        });
        return found!;
    }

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
