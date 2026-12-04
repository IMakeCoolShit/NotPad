using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace NotPad.Views;

/// <summary>
/// A left-button press on a tile or card that becomes a drag only once the pointer has moved, so a click, a
/// double-click and the context menu all keep working.
/// </summary>
internal sealed class PendingDrag
{
    /// <summary>How far the pointer travels with the button held before a press becomes a drag.</summary>
    private const double DRAG_START_DISTANCE = 6;

    private PointerPressedEventArgs? _pressed;
    private Point _pressPoint;

    /// <summary>Remembers a left-button press on <paramref name="target"/>.</summary>
    public void Press(PointerPressedEventArgs e, Control target)
    {
        _pressed = e;
        _pressPoint = e.GetPosition(target);
    }

    /// <summary>
    /// The remembered press, handed over once, when the pointer has moved far enough with the button still held;
    /// otherwise null. Releasing the button forgets the press.
    /// </summary>
    public PointerPressedEventArgs? TryStart(PointerEventArgs e, Control target)
    {
        if (_pressed == null)
        {
            return null;
        }

        if (!e.GetCurrentPoint(target).Properties.IsLeftButtonPressed)
        {
            _pressed = null;
            return null;
        }

        var delta = e.GetPosition(target) - _pressPoint;
        if (Math.Abs(delta.X) < DRAG_START_DISTANCE && Math.Abs(delta.Y) < DRAG_START_DISTANCE)
        {
            return null;
        }

        var pressed = _pressed;
        _pressed = null;
        return pressed;
    }

    /// <summary>Forgets the press, as on pointer release.</summary>
    public void Cancel() => _pressed = null;
}
