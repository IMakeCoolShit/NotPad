using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The recording pill: Saving is shown and locks Stop, and a double click stops once.</summary>
public sealed class RecordingIndicatorHeadlessTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task ApplySaving_ShowsSavingAndDisablesStopAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                RecordingIndicatorWindow pill = new(() => Task.CompletedTask, _ => { });

                pill.Apply(new RecordingIndicatorState("0:42", RecordingIndicatorMode.Recording));
                Assert.Equal("0:42", pill.ElapsedText);
                Assert.True(pill.StopButton.IsEnabled);

                pill.Apply(new RecordingIndicatorState("0:43", RecordingIndicatorMode.Saving));
                Assert.StartsWith("Saving", pill.ElapsedText, StringComparison.Ordinal);
                Assert.False(pill.StopButton.IsEnabled);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task DoubleClick_StopsOnceAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                TaskCompletionSource stopping = new();
                var calls = 0;
                List<Exception> errors = [];
                RecordingIndicatorWindow pill = new(
                    () =>
                    {
                        calls++;
                        return stopping.Task;
                    },
                    errors.Add);

                pill.StopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pill.StopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                stopping.SetResult();
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, calls);
                Assert.Empty(errors);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task StopThrows_IsReportedNotCrashedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                List<Exception> errors = [];
                RecordingIndicatorWindow pill = new(() => Task.FromException(new InvalidOperationException("boom")), errors.Add);

                pill.StopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();

                Assert.IsType<InvalidOperationException>(Assert.Single(errors));
                return true;
            },
            CancellationToken.None);
}
