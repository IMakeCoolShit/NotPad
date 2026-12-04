namespace NotPad.Core.Hotkeys.Linux;

/// <summary>The X11 numbers behind the chords, and the lock-modifier expansion.</summary>
/// <remarks>
/// No <c>[SupportedOSPlatform("linux")]</c>: this is arithmetic over <c>X.h</c> constants, and the
/// annotation would make <c>CA1416</c> fail the unit tests that run it on Windows.
/// </remarks>
internal static class X11HotkeyChords
{
    internal const uint SHIFT_MASK = 1u << 0;

    /// <summary>CapsLock.</summary>
    internal const uint LOCK_MASK = 1u << 1;

    internal const uint CONTROL_MASK = 1u << 2;

    /// <summary>NumLock on every mainstream layout.</summary>
    internal const uint MOD2_MASK = 1u << 4;

    /// <summary>ScrollLock, by the convention every X hotkey daemon uses.</summary>
    internal const uint MOD5_MASK = 1u << 7;

    /// <summary>The chord every shortcut shares, before the lock modifiers are folded in.</summary>
    internal const uint BASE_MODIFIER_MASK = CONTROL_MASK | SHIFT_MASK;

    /// <summary><c>XK_1</c>. A keysym, not a keycode: the keycode is per-keyboard and is looked up.</summary>
    internal const nuint KEYSYM_1 = 0x0031;

    /// <summary><c>XK_2</c>.</summary>
    internal const nuint KEYSYM_2 = 0x0032;

    /// <summary><c>XK_3</c>.</summary>
    internal const nuint KEYSYM_3 = 0x0033;

    /// <summary>The three modifiers a lit indicator lamp adds to a key event's state.</summary>
    /// <remarks>
    /// Held as a field rather than written out inside <see cref="Expand"/> so the set the type
    /// documents and the set it actually grabs cannot drift apart.
    /// </remarks>
    private static readonly uint[] _lockModifiers = [LOCK_MASK, MOD2_MASK, MOD5_MASK];

    /// <summary>The keysym each hotkey is bound to.</summary>
    /// <remarks>
    /// The discard arm cannot be reached from the current enum, and is not an exception because a
    /// hotkey added later must not turn a startup registration into a crash. A keysym of
    /// zero resolves to keycode zero, which <c>X11GlobalHotkeys.Register</c> already reports as
    /// "this keyboard layout has no key for that chord".
    /// </remarks>
    internal static nuint KeysymFor(GlobalHotkey hotkey) => hotkey switch
    {
        GlobalHotkey.Screenshot => KEYSYM_1,
        GlobalHotkey.ToggleRecording => KEYSYM_2,
        GlobalHotkey.QuickCapture => KEYSYM_3,
        _ => 0
    };

    /// <summary>
    /// <paramref name="baseMask"/> combined with every subset of the three lock modifiers, so the
    /// chord fires with CapsLock, NumLock or ScrollLock on. Eight masks, ascending, no duplicates.
    /// </summary>
    /// <remarks>
    /// A passive grab matches the exact modifier mask, and lock modifiers are part of it, so one grab stops
    /// working when NumLock is on. The lock set is fixed (ScrollLock is Mod5 on every mainstream desktop) rather
    /// than read from the server; a superfluous grab is harmless.
    /// </remarks>
    internal static uint[] Expand(uint baseMask)
    {
        // A three-bit counter over the lock modifiers: bit set means that modifier is folded in.
        // Ascending because the subsets are enumerated in numeric order and each lock bit is
        // strictly above the ones below it.
        var combinations = 1 << _lockModifiers.Length;
        var masks = new uint[combinations];

        for (var combination = 0; combination < combinations; combination++)
        {
            var mask = baseMask;

            for (var index = 0; index < _lockModifiers.Length; index++)
            {
                if ((combination & (1 << index)) != 0)
                {
                    mask |= _lockModifiers[index];
                }
            }

            masks[combination] = mask;
        }

        return masks;
    }
}
