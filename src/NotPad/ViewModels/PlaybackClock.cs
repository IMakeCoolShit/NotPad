using Avalonia.Threading;

namespace NotPad.ViewModels;

/// <summary>
/// The playhead clock shared by the recording player and the recording editor: a position that runs at a speed while
/// started, and a render-priority tick that asks the owner to show the moment it has reached.
/// </summary>
/// <remarks>
/// <para>
/// The position is the moment last set plus the time run since, read from <see cref="TimeProvider"/> rather than
/// counted in ticks, so a slow tick shows a later frame instead of slowing playback down. A test passes a manual
/// <see cref="TimeProvider"/> and moves time itself.
/// </para>
/// <para>
/// It also remembers whether it was running when a scrub began, so letting go of the thumb resumes playback only when
/// grabbing it paused it.
/// </para>
/// </remarks>
internal sealed class PlaybackClock : IDisposable
{
    private const int TICK_MS = 16;

    /// <summary>With the screen's frames to tick on, the timer only stands in when none has come for this long (a hidden window).</summary>
    private const int FRAMES_STALE_MS = 100;

    private readonly TimeProvider _time;
    private readonly Action _onTick;
    private readonly DispatcherTimer _timer;

    private long _startedAt;
    private double _baseMs;
    private double _speed = 1.0d;
    private bool _resumeAfterSeek;
    private bool _disposed;
    private Action<Action<TimeSpan>>? _requestFrame;
    private bool _frameRequested;
    private long _lastFrameAt;

    public PlaybackClock(TimeProvider time, Action onTick)
    {
        _time = time;
        _onTick = onTick;
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(TICK_MS) };
        _timer.Tick += OnTimerTick;
    }

    public bool IsRunning { get; private set; }

    /// <summary>True between <see cref="BeginSeek"/> and <see cref="EndSeek"/>: the thumb is being dragged.</summary>
    public bool IsSeeking { get; private set; }

    /// <summary>Where the playhead is now: the moment last set, plus the time run since at <see cref="Speed"/>.</summary>
    public double PositionMs => IsRunning ? _baseMs + (_time.GetElapsedTime(_startedAt).TotalMilliseconds * _speed) : _baseMs;

    /// <summary>The playback rate. Changing it while running applies from now, not to the time already played.</summary>
    public double Speed
    {
        get => _speed;
        set
        {
            if (IsRunning)
            {
                _baseMs = PositionMs;
                _startedAt = _time.GetTimestamp();
            }

            _speed = value;
        }
    }

    /// <summary>Starts running from the current position and starts ticking.</summary>
    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        _startedAt = _time.GetTimestamp();
        IsRunning = true;
        _lastFrameAt = _startedAt;
        _timer.Start();
        RequestFrame();
    }

    /// <summary>
    /// Ticks on the screen's own frames from now on, through <paramref name="requestFrame"/> (a window's
    /// <c>RequestAnimationFrame</c>), so each picture goes up on a refresh rather than on a timer that runs at a
    /// coarser, uneven step and shows some pictures a refresh longer than others: the judder of a timer-driven player.
    /// The timer stays as a stand-in while no frames come.
    /// </summary>
    public void TickOnFrames(Action<Action<TimeSpan>> requestFrame)
    {
        _requestFrame = requestFrame;
        RequestFrame();
    }

    /// <summary>Stops at the current position and stops ticking.</summary>
    public void Stop()
    {
        if (!IsRunning)
        {
            return;
        }

        _baseMs = PositionMs;
        IsRunning = false;
        _timer.Stop();
    }

    /// <summary>Puts the playhead at <paramref name="positionMs"/>; a running clock carries on from there.</summary>
    public void MoveTo(double positionMs)
    {
        _baseMs = positionMs;
        if (IsRunning)
        {
            _startedAt = _time.GetTimestamp();
        }
    }

    /// <summary>The thumb was grabbed: remembers whether the clock was running. The owner pauses.</summary>
    public void BeginSeek()
    {
        _resumeAfterSeek = IsRunning;
        IsSeeking = true;
    }

    /// <summary>The thumb was let go: true when playback should resume.</summary>
    /// <remarks>
    /// The intent is consumed rather than left set. A view wires this to both <c>PointerReleased</c> and
    /// <c>PointerCaptureLost</c>, so it can run without a matching <see cref="BeginSeek"/> — and a stale flag would
    /// restart playback the user had paused.
    /// </remarks>
    public bool EndSeek()
    {
        IsSeeking = false;
        var resume = _resumeAfterSeek;
        _resumeAfterSeek = false;
        return resume;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IsRunning = false;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsRunning)
        {
            return;
        }

        // The screen's frames tick instead while they come; the timer only stands in for them when they stop.
        if (_requestFrame == null || _time.GetElapsedTime(_lastFrameAt).TotalMilliseconds > FRAMES_STALE_MS)
        {
            _onTick();
        }
    }

    private void RequestFrame()
    {
        if (_requestFrame is not { } request || _frameRequested || !IsRunning || _disposed)
        {
            return;
        }

        _frameRequested = true;
        request(OnFrame);
    }

    private void OnFrame(TimeSpan _)
    {
        _frameRequested = false;
        if (_disposed || !IsRunning)
        {
            return;
        }

        _lastFrameAt = _time.GetTimestamp();
        _onTick();
        RequestFrame();
    }
}
