namespace NotPad.ViewModels;

/// <summary>What a tab's context menu asks the shell to do with it.</summary>
internal enum TabCommand
{
    CloseOthers,
    CloseToTheRight,
    CopyFilePath,
    RevealInFolder,
    ShowHistory
}
