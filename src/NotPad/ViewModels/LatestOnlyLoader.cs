namespace NotPad.ViewModels;

/// <summary>
/// Runs one frame load at a time for a player or editor and, when it finishes, loads whatever is wanted by then:
/// requests that arrive mid-load replace each other, so only the latest is ever fetched.
/// </summary>
/// <remarks>
/// A newer request waits for the running load rather than cancelling it: a frame can be a whole ffmpeg run or a
/// multi-megabyte decode, and cancelling each one as a thumb is dragged would mean none ever finished. All calls are
/// on the UI thread, so the flags need no lock.
/// </remarks>
/// <param name="chooseNext">Given what is wanted (null before the first request), what to load now, or null for nothing.</param>
/// <param name="load">Loads one request and handles its own failures; the next load starts when it returns.</param>
internal sealed class LatestOnlyLoader<TRequest>(Func<TRequest?, TRequest?> chooseNext, Func<TRequest, Task> load)
    where TRequest : struct
{
    private bool _inFlight;

    /// <summary>The latest request, or null before the first.</summary>
    public TRequest? Wanted { get; private set; }

    /// <summary>Records what is wanted now without starting anything: <see cref="Pump"/> does that.</summary>
    public void Want(TRequest request) => Wanted = request;

    /// <summary>Records what is wanted and starts loading it if nothing is running.</summary>
    public void Request(TRequest request)
    {
        Wanted = request;
        Pump();
    }

    /// <summary>Starts the one load worth doing next, if none is already running.</summary>
    public void Pump()
    {
        if (_inFlight || chooseNext(Wanted) is not { } next)
        {
            return;
        }

        _inFlight = true;
        _ = RunAsync(next);
    }

    private async Task RunAsync(TRequest request)
    {
        try
        {
            await load(request);
        }
        finally
        {
            _inFlight = false;
        }

        // Outside the finally: the load handled its own failures, and the next pump must see the flag cleared.
        Pump();
    }
}
