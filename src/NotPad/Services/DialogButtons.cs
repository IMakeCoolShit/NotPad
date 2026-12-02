namespace NotPad.Services;

/// <summary>The button labels the shared dialogs use, so two prompts never disagree.</summary>
/// <remarks>
/// <para>
/// "Cancel" and "Delete" were written as literals in four files, including the two destructive
/// confirmations. Two prompts that mean the same thing and spell the button differently is the
/// kind of drift nobody notices until a screenshot of one is filed against the other.
/// </para>
/// <para>
/// The members are SCREAMING_SNAKE rather than the PascalCase usual for a
/// name catalogue, because the <c>.editorconfig</c> constant rule applies to every accessibility
/// and is promoted to an error. <c>AppConstants</c> and <c>RecordingFormat</c> resolved the same
/// collision the same way.
/// </para>
/// </remarks>
internal static class DialogButtons
{
    public const string OK = "OK";

    public const string CANCEL = "Cancel";

    public const string DELETE = "Delete";
}
