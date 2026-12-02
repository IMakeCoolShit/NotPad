using Avalonia;
using Avalonia.Headless;

namespace NotPad.Tests;

/// <summary>The application, on the headless platform with real Skia rendering so frames can be captured.</summary>
internal static class HeadlessShellApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();
}
