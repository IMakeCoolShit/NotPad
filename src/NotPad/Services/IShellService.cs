namespace NotPad.Services;

/// <summary>Hands a file to the operating system's own handler, under a whitelist.</summary>
/// <remarks>
/// <para>
/// <b>This is the only place in the application that can start another process, and it is
/// deliberately hostile about it.</b> <c>UseShellExecute</c> means the OS chooses what to run,
/// so a path that reached here unchecked would be an arbitrary-execution primitive. It therefore
/// refuses anything outside the attachments folder, anything whose extension is not a known
/// image type, and every <c>.nxrec</c> — which no OS can open anyway, and which the UI routes to
/// the built-in viewer instead.
/// </para>
/// <para>
/// Two narrower doors exist beside it. <see cref="TryOpenWebAddress"/> hands only an absolute
/// http or https URI to the default browser, so a <c>file:</c> or <c>javascript:</c> link in a
/// note can never launch anything. <see cref="TryRevealFileInFolder"/> opens the file manager on
/// an existing file's folder without executing the file.
/// </para>
/// <para>
/// Refusal is a return value with a reason rather than an exception, because "this cannot be
/// opened externally" is an expected answer that the caller turns into a disabled menu item or a
/// one-line message, not a failure.
/// </para>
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
