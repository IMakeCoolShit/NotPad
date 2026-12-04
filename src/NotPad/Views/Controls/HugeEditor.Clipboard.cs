using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    private const int COPY_CHAR_LIMIT = 64 * 1024 * 1024;

    /// <summary>Room per line, when sizing Copy with Functions' readable text, for the longest readable prefix.</summary>
    private const int READABLE_PREFIX_ALLOWANCE = 16;

    /// <summary>The name of Copy with Functions' private clipboard format; tests build the same format from it.</summary>
    internal const string LINE_FUNCTIONS_FORMAT_NAME = "NotPad.LineFunctions";

    /// <summary>Copy with Functions' private clipboard format: clean text plus functions (<see cref="LineFunctionClipboard"/>).</summary>
    private static readonly DataFormat<string> _lineFunctionsFormat = DataFormat.CreateStringApplicationFormat(LINE_FUNCTIONS_FORMAT_NAME);

    /// <summary>
    /// Optional first crack at a paste. If set and it returns true, the built-in text paste is skipped —
    /// the host used it to turn a clipboard image/file into an attachment + link. Keeps this control free
    /// of any attachment or service dependency.
    /// </summary>
    public Func<Task<bool>>? PasteInterceptor { get; set; }

    /// <summary>Plain text was pasted; says whether the document was blank before, so the host can pick a language.</summary>
    public event EventHandler<PastedTextEventArgs>? TextPasted;

    /// <summary>True when the document holds nothing but whitespace (checked only for short documents).</summary>
    private bool IsDocumentBlank()
    {
        if (_document == null || _document.LineCount > 3)
        {
            return _document == null;
        }

        for (long i = 0; i < _document.LineCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(_document.GetLine(i)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Copy with Functions: the selection as readable text with prefixes for other apps, plus the private format a note
    /// pastes back with its functions. No-op without a selection or on a tab that has no functions.
    /// </summary>
    public void CopyWithFunctions() => _ = CopyWithFunctionsAsync();

    /// <summary>Copies the selection, then deletes it.</summary>
    public void Cut() => _ = CopyAsync(cut: true);

    /// <summary>Copies the selection to the clipboard.</summary>
    public void Copy() => _ = CopyAsync(cut: false);

    /// <summary>Pastes clipboard text at the caret.</summary>
    public void Paste() => _ = PasteAsync();

    private async Task CopyAsync(bool cut)
    {
        if (!HasSelection || _document == null)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        if (_functionColumnEnabled && _document is InMemoryDocument { FunctionCount: > 0 } memory
            && BuildFunctionCopy(memory, sl, sc, el, ec, LineFunctionClipboard.TodoPrefixOf) is { } withTodos)
        {
            if (cut)
            {
                DeleteSelectionIfAny();
                AfterMutation();
            }

            await WriteFunctionCopyAsync(clipboard, withTodos.Readable, withTodos.Payload);
            return;
        }

        var text = _document.GetTextRange(sl, sc, el, ec, COPY_CHAR_LIMIT);
        if (text == null)
        {
            return;
        }

        // For a cut, delete the selection BEFORE awaiting the clipboard: awaiting first would let input
        // arriving during the write shift the selection (deleting the wrong range), and a clipboard failure
        // would skip the delete entirely — a silent Ctrl+X that copies nothing and removes nothing.
        if (cut)
        {
            DeleteSelectionIfAny();
            AfterMutation();
        }

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The clipboard is often momentarily locked by another app. The edit (for a cut) already
            // happened; there is nothing to roll back, so this is best-effort.
        }
    }

    /// <summary>Copy with Functions: puts the readable text and the private payload on the clipboard in one write.</summary>
    /// <remarks>
    /// The private format is written here, beside Copy's own direct clipboard use, rather than through the shell's
    /// clipboard service: the control never sees that service, and nothing else needs the format. The selection's length
    /// is measured first (no copies), so the limit refuses before anything is built and both builders are sized once.
    /// </remarks>
    private async Task CopyWithFunctionsAsync()
    {
        if (!HasSelection || !_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        if (BuildFunctionCopy(memory, sl, sc, el, ec, LineFunctionClipboard.PrefixOf) is not { } copy)
        {
            return;   // as Copy: past the limit nothing is copied
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await WriteFunctionCopyAsync(clipboard, copy.Readable, copy.Payload);
        }
    }

    /// <summary>
    /// The selection as readable text (each line led by <paramref name="prefixOf"/> its function) and the private payload
    /// (clean text plus functions). Null past the copy limit, measured before anything is built.
    /// </summary>
    private static (string Readable, string Payload)? BuildFunctionCopy(
        InMemoryDocument memory, long sl, int sc, long el, int ec, Func<LineFunction, string> prefixOf)
    {
        long length = 0;
        for (var line = sl; line <= el; line++)
        {
            var lineLength = memory.GetLineLength(line);
            var from = line == sl ? Math.Min(sc, lineLength) : 0;
            var to = line == el ? Math.Clamp(ec, from, lineLength) : lineLength;
            length += to - from + 1;
            if (length > COPY_CHAR_LIMIT)
            {
                return null;
            }
        }

        // One pass: the clean fragments (for the payload and its hashes) and the readable text, prefixes included.
        var count = (int)(el - sl + 1);
        List<string> fragments = new(count);
        List<LineFunction> functions = new(count);
        StringBuilder readable = new((int)Math.Min(length + (long)count * READABLE_PREFIX_ALLOWANCE, Array.MaxLength));
        for (var line = sl; line <= el; line++)
        {
            var text = memory.GetLine(line);
            var from = line == sl ? Math.Min(sc, text.Length) : 0;
            var to = line == el ? Math.Clamp(ec, from, text.Length) : text.Length;
            var fragment = text[from..to];

            // A line that gives only its line break (the first selected from its end, the last only up to its start)
            // gives no function: nothing of its text is copied.
            var breakOnly = el > sl && ((line == el && ec == 0) || (line == sl && from >= text.Length));
            var function = breakOnly ? LineFunction.None : memory.GetFunction(line);
            fragments.Add(fragment);
            functions.Add(function);
            if (line > sl)
            {
                readable.Append('\n');
            }

            readable.Append(prefixOf(function)).Append(fragment);
        }

        return (readable.ToString(), LineFunctionClipboard.ToPayload(fragments, functions));
    }

    /// <summary>Puts readable text and the private payload on the clipboard in one write. Best-effort, as Copy.</summary>
    private async Task WriteFunctionCopyAsync(IClipboard clipboard, string readable, string payload)
    {
        DataTransfer transfer = new();
        transfer.Add(DataTransferItem.CreateText(readable));
        transfer.Add(DataTransferItem.Create(_lineFunctionsFormat, payload));
        try
        {
            await clipboard.SetDataAsync(transfer);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Best-effort, as Copy: the clipboard is often momentarily locked by another app.
            Log?.Warn($"HugeEditor - copy with functions failed - Reason={exception.GetType().Name}");
        }
    }

    private async Task PasteAsync()
    {
        // The host may claim the paste first (e.g. an image/file on the clipboard becomes an attachment
        // and a [name] link). If it handles it, skip the plain text paste.
        if (PasteInterceptor != null && await PasteInterceptor())
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        // One clipboard request: the formats it lists decide whether the private payload is read at all.
        IAsyncDataTransfer? data;
        try
        {
            data = await clipboard.TryGetDataAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A locked or odd clipboard: there is nothing to paste this time.
            Log?.Warn($"HugeEditor - clipboard unreadable - Reason={exception.GetType().Name}");
            return;
        }

        if (data == null)
        {
            return;
        }

        using (data)
        {
            // Copy with Functions: a note gets the clean text with its functions; anywhere without functions, the clean text.
            var payload = await ReadLineFunctionsPayloadAsync(data);
            if (_document != null && LineFunctionClipboard.TryParse(payload, out var fragments, out var functions))
            {
                PasteWithFunctions(fragments, functions);
                return;
            }

            var text = await data.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text) && _document != null)
            {
                var wasBlank = IsDocumentBlank();
                InsertText(text);
                TextPasted?.Invoke(this, new PastedTextEventArgs(text, wasBlank));
            }
        }
    }

    /// <summary>
    /// Inserts lines with their functions over the selection (or at the caret), as one undo step, by the same rules as a
    /// paste of Copy with Functions. A tab without functions gets the plain text.
    /// </summary>
    public void InsertWithFunctions(string[] lines, LineFunction[] functions) => PasteWithFunctions(lines, functions);

    /// <summary>
    /// Pastes Copy with Functions' fragments over the selection, as one undo step. A single fragment pasted inside a line
    /// (text kept before or after it) keeps that line's function, unless the line has none: a word does not retag a line.
    /// </summary>
    private void PasteWithFunctions(string[] fragments, LineFunction[] functions)
    {
        if (!_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            InsertText(string.Join('\n', fragments));
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        if (fragments.Length == 1)
        {
            var first = memory.GetLine(sl);
            var last = memory.GetLine(el);
            var host = !string.IsNullOrWhiteSpace(first[..Math.Min(sc, first.Length)]) ? memory.GetFunction(sl) : LineFunction.None;
            if (host == LineFunction.None && !string.IsNullOrWhiteSpace(last[Math.Min(ec, last.Length)..]))
            {
                host = memory.GetFunction(el);
            }

            if (host != LineFunction.None)
            {
                functions = [host];
            }
        }

        var (line, column) = memory.ReplaceRange(sl, sc, el, ec, fragments, functions);
        SetCaret(line, column);
        AfterMutation();
    }

    /// <summary>Reads Copy with Functions' private format when the clipboard lists it, or null when absent or unreadable.</summary>
    private async Task<string?> ReadLineFunctionsPayloadAsync(IAsyncDataTransfer data)
    {
        try
        {
            return data.Contains(_lineFunctionsFormat) ? await data.TryGetValueAsync(_lineFunctionsFormat) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A locked or odd clipboard: the ordinary text paste still runs.
            Log?.Warn($"HugeEditor - line functions payload unreadable - Reason={exception.GetType().Name}");
            return null;
        }
    }
}
