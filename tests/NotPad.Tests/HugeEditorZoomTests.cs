using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Ctrl+mouse wheel in the editor asks for a zoom step instead of scrolling.</summary>
public sealed class HugeEditorZoomTests
{
    private const int LINE_COUNT = 500;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    private static readonly Point _middle = new(300, 150);

    [Fact]
    public Task CtrlWheelUp_RaisesZoomInAndDoesNotScrollAsync() =>
        RunAsync((window, editor, steps) =>
        {
            editor.ScrollToLine(10);
            window.MouseWheel(_middle, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([1], steps);
            Assert.Equal(10, editor.FirstVisibleLine);
        });

    [Fact]
    public Task CtrlWheelDown_RaisesZoomOutAsync() =>
        RunAsync((window, _, steps) =>
        {
            window.MouseWheel(_middle, new Vector(0, -1), RawInputModifiers.Control);
            window.MouseWheel(_middle, new Vector(0, -2), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([-1, -1, -1], steps);
        });

    [Fact]
    public Task PlainWheel_StillScrollsAsync() =>
        RunAsync((window, editor, steps) =>
        {
            editor.ScrollToLine(10);
            window.MouseWheel(_middle, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(steps);
            Assert.True(editor.FirstVisibleLine > 10);
        });

    [Fact]
    public Task FractionalDeltas_AccumulateToOneStepAsync() =>
        RunAsync((window, _, steps) =>
        {
            for (var i = 0; i < 3; i++)
            {
                window.MouseWheel(_middle, new Vector(0, 0.4), RawInputModifiers.Control);
            }

            Dispatcher.UIThread.RunJobs();
            Assert.Equal([1], steps);   // 1.2 accumulated: one notch, 0.2 carried

            // Reversing drops the carried part, so it takes a full notch the other way.
            window.MouseWheel(_middle, new Vector(0, -0.6), RawInputModifiers.Control);
            window.MouseWheel(_middle, new Vector(0, -0.6), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([1, -1], steps);
        });

    private static Task RunAsync(Action<Window, HugeEditor, List<int>> body) =>
        _session.Value.Dispatch(
            () =>
            {
                HugeEditor editor = new();
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                editor.SetDocument(new InMemoryDocument(string.Join('\n', Enumerable.Range(1, LINE_COUNT))));
                Dispatcher.UIThread.RunJobs();

                List<int> steps = [];
                editor.ZoomRequested += (_, step) => steps.Add(step);
                try
                {
                    body(window, editor, steps);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);
}
