using Avalonia.Input;

namespace NotPad.Views.Controls;

/// <summary>
/// The system's cursors, made once for the app and shared by every control: a <see cref="Cursor"/> holds a platform
/// handle, and one made per control (every timeline, picture overlay and note editor opened) was never given back.
/// </summary>
/// <remarks>Used on the UI thread only; the cursors live as long as the app and are not disposed.</remarks>
internal static class StandardCursors
{
    private static readonly Dictionary<StandardCursorType, Cursor> _made = [];

    /// <summary>The one shared cursor of <paramref name="type"/>, made the first time it is asked for.</summary>
    public static Cursor Get(StandardCursorType type)
    {
        if (!_made.TryGetValue(type, out var cursor))
        {
            cursor = new Cursor(type);
            _made[type] = cursor;
        }

        return cursor;
    }
}
