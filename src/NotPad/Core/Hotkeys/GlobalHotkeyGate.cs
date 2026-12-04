namespace NotPad.Core.Hotkeys;

/// <summary>Swallows a second fire of the same chord inside a very short window.</summary>
/// <remarks>
/// Both platform grabs already take the chord away from normal keyboard input, so this is a cheap guard
/// against a duplicated dispatch, and it absorbs X11 auto-repeat where detectable auto-repeat is unsupported.
/// The 200 ms window is short enough not to refuse a deliberate start-then-stop. The timestamp is a parameter
/// so the type is testable without a clock or sleeps.
/// </remarks>
internal sealed class GlobalHotkeyGate
{
    /// <summary>Milliseconds after an accepted press during which the same chord is refused.</summary>
    internal const int REPEAT_SUPPRESSION_MS = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<GlobalHotkey, long> _lastAcceptedMs = [];

    /// <summary>True when this press should act. False when it is a repeat to be swallowed.</summary>
    /// <remarks>
    /// Each hotkey has its own timestamp, so a recording can start right after a screenshot. A reading that goes
    /// backwards accepts rather than refuses, so one bad reading cannot block the chord for ever.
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
