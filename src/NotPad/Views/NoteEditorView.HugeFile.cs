using System.ComponentModel;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.ViewModels;

namespace NotPad.Views;

public partial class NoteEditorView
{
    private void OnHugeDocumentChanged(IEditorDocument? document)
    {
        Editor.SetDocument(document);
        _documentReady = document != null;
        if (_documentReady)
        {
            ApplyPendingPlace();
        }

        IndexingOverlay.IsVisible = false;
        IndexingFailure.IsVisible = false;
        SyncScrollBar();
        FocusEditorIfReady();
    }

    private void OnHugeViewInvalidated()
    {
        Editor.Refresh();
        SyncScrollBar();
    }

    private void OnHugeScrollToLine(long line, int column) =>
        Dispatcher.UIThread.Post(() => Editor.MoveCaretTo(line, column), DispatcherPriority.Background);

    private void OnHugePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_tab is not { IsHugeFile: true } tab || tab.HugeFile is not { } huge)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(LargeFileViewModel.IsIndexing):
                IndexingOverlay.IsVisible = huge.IsIndexing && !_documentReady && !huge.HasFailure;
                break;
            case nameof(LargeFileViewModel.FailureText):
            case nameof(LargeFileViewModel.HasFailure):
                IndexingFailure.Text = huge.FailureText ?? string.Empty;
                IndexingFailure.IsVisible = huge.HasFailure;
                if (huge.HasFailure)
                {
                    IndexingOverlay.IsVisible = false;
                }

                break;
            case nameof(LargeFileViewModel.StatusText):
                tab.NotifyEditorStatusChanged();
                break;
        }
    }
}
