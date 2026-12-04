namespace NotPad.Services;

/// <summary>Hands a file to the operating system's own handler, under a whitelist.</summary>
/// <remarks>
/// The only place that starts another process. Because <c>UseShellExecute</c> lets the OS choose what runs,
/// it refuses anything outside the attachments folder, any non-image extension and every <c>.nxrec</c>.
/// <see cref="TryOpenWebAddress"/> accepts only absolute http(s) URIs, and
/// <see cref="TryRevealFileInFolder"/> never executes the file. Refusal is a return value with a reason, not
/// an exception.
/// </remarks>
internal interface IShellService
{
    /// <summary>Opens the file with the OS handler. False, with a reason, when refused.</summary>
    public bool TryOpenExternally(string absolutePath, out string? refusalReason);

    /// <summary>Shows the file in the platform file manager. False when refused or unavailable.</summary>
    public bool TryRevealInFileManager(string absolutePath);

    /// <summary>Opens an http(s) address in the default browser. False, with a reason, when refused.</summary>
    public bool TryOpenWebAddress(Uri address, out string? refusalReason);

    /// <summary>Shows any existing file (a note's linked file) in the file manager. Never runs it.</summary>
    public bool TryRevealFileInFolder(string absolutePath);
}
