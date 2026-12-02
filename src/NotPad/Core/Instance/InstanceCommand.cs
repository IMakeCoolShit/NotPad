namespace NotPad.Core.Instance;

/// <summary>What a second copy of the application asks the running one to do.</summary>
/// <remarks>The companion record <see cref="InstanceCommand"/> lives in this file with it.</remarks>
internal enum InstanceCommandKind
{
    /// <summary>Bring the shell window forward (a plain relaunch).</summary>
    Show = 1,

    /// <summary>Open the quick-note box (<c>--quick-note</c>).</summary>
    QuickNote = 2,

    /// <summary>Open a file given on the command line.</summary>
    Open = 3
}

/// <summary>One request forwarded from a second copy of the application to the running one.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Path">The full path to open; set only for <see cref="InstanceCommandKind.Open"/>.</param>
internal sealed record InstanceCommand(InstanceCommandKind Kind, string? Path);
