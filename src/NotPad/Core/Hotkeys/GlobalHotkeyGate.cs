namespace NotPad.Core.Hotkeys;

/// <summary>Swallows a second fire of the same chord inside a very short window.</summary>
/// <remarks>
/// <para>
/// <b>It should never have anything to do.</b> Both <c>RegisterHotKey</c> and <c>XGrabKey</c> take
/// the chord away from ordinary keyboard input, so the window key binding and the global path
/// cannot both see one press. This exists because "should never" is a claim about two operating
/// systems' input stacks, and the cost of being wrong is two screenshots for one keypress on a
/// configuration nobody tested — while the cost of being right is one comparison per press.
/// </para>
/// <para>
/// It also absorbs X11 key auto-repeat on the servers where <c>XkbSetDetectableAutoRepeat</c>
/// reports itself unsupported, which is the case the Windows <c>MOD_NOREPEAT</c> flag covers for
/// free.
/// </para>
/// <para>
/// <b>The window is 200 ms, and that is a ceiling rather than a tuning knob.</b> It is long enough
/// to cover a duplicated dispatch and short enough that a user who genuinely means to start and
/// immediately stop a recording is not refused — and if they beat it, the recording is discarded as
/// <c>DiscardedEmpty</c> anyway, which is the same outcome.
/// </para>
/// <para>
/// The timestamp is a parameter rather than a clock read inside, so the whole type is a pure
/// function of its inputs and is testable without a fake clock, a <c>TimeProvider</c> or a new
/// package. The rejected alternative — reading <c>Environment.TickCount64</c> in here — makes every
/// boundary test a <c>Thread.Sleep</c>, which is the kind of test that fails on a loaded build
/// machine and gets deleted rather than fixed.
/// </para>
/// </remarks>
internal sealed class GlobalHotkeyGate
{
    /// <summary>Milliseconds after an accepted press during which the same chord is refused.</summary>
    internal const int REPEAT_SUPPRESSION_MS = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<GlobalHotkey, long> _lastAcceptedMs = [];

    /// <summary>True when this press should act. False when it is a repeat to be swallowed.</summary>
    /// <remarks>
    /// <para>
    /// The two hotkeys are independent: starting a recording immediately after a screenshot is a
    /// normal thing to do, and a single shared timestamp would refuse it.
    /// </para>
    /// <para>
    /// <b>A reading that went backwards accepts rather than refuses.</b>
    /// <c>Environment.TickCount64</c> never does, so this is unreachable from the real caller — but
    /// the alternative, a negative elapsed time comparing as "inside the window", is a gate that
    /// refuses every press for ever after one bad reading. Failing open costs at most one extra
    /// screenshot; failing closed costs the feature.
    /// </para>
    /// </remarks>
    /// <param name="hotkey">Which chord was pressed.</param>
    /// <param name="timestampMs">A monotonic reading; the caller passes <c>Environment.TickCount64</c>.</param>
    public bool TryAccept(GlobalHotkey hotkey, long timestampMs)
    {
        lock (_gate)
        {
            if (_lastAcceptedMs.TryGetValue(hotkey, out var lastAcceptedMs))
            {
                var elapsedMs = timestampMs - lastAcceptedMs;

                if (elapsedMs >= 0 && elapsedMs < REPEAT_SUPPRESSION_MS)
                {
                    return false;
                }
            }

            _lastAcceptedMs[hotkey] = timestampMs;
            return true;
        }
    }
}
