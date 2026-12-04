namespace NotPad.Services;

/// <summary>The button labels the shared dialogs use, so two prompts never disagree.</summary>
/// <remarks>
/// SCREAMING_SNAKE names because the <c>.editorconfig</c> constant rule applies at every accessibility and
/// is an error.
/// </remarks>
internal static class DialogButtons
{
    public const string OK = "OK";

    public const string CANCEL = "Cancel";

    public const string DELETE = "Delete";
}
