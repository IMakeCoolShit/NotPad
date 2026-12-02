namespace NotPad.Core.Sync;

/// <summary>The folder sync switch and folder, stored as JSON under <c>app_meta</c>.</summary>
internal sealed class SyncPreferences
{
    public bool Enabled { get; set; }

    public string? FolderPath { get; set; }
}