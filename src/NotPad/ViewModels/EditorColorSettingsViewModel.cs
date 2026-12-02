using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Notes;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>One line function's text colour in Settings; an empty hex means the theme's colour.</summary>
internal sealed partial class FunctionColorItem(string name, string resourceKey, Func<Task> apply) : ObservableObject
{
    /// <summary>The swatches offered beside each function.</summary>
    public static IReadOnlyList<string> Palette { get; } =
        ["#5EA0FF", "#4EC27A", "#E2B93B", "#E88B4A", "#E05A5A", "#C586C0", "#2BB5B5", "#8A909C"];

    public string Name => name;

    public string ResourceKey => resourceKey;

    public IReadOnlyList<string> Swatches => Palette;

    [ObservableProperty]
    public partial string Hex { get; set; } = string.Empty;

    /// <summary>A swatch click: takes that colour and applies it at once.</summary>
    [RelayCommand]
    private Task PickAsync(string? hex)
    {
        Hex = hex ?? string.Empty;
        return apply();
    }
}

/// <summary>The saved editor look: font, line spacing, current-line band.</summary>
internal sealed class EditorLookPreferences
{
    public string? FontFamily { get; set; }

    public double LineSpacing { get; set; } = EditorLook.DEFAULT_LINE_SPACING;

    public bool HighlightCurrentLine { get; set; } = true;

    public int IndentSize { get; set; } = AppConstants.EDITOR_INDENTATION_SIZE;

    public bool AutoIndent { get; set; } = true;

    public bool AutoClose { get; set; } = true;
}

/// <summary>A font or spacing choice shown in a Settings dropdown.</summary>
internal sealed record FontChoice(string Name, string Value);

/// <summary>A line spacing choice shown in Settings.</summary>
internal sealed record SpacingChoice(string Name, double Value);

/// <summary>One background colour offered in Settings; an empty hex means "follow the theme".</summary>
internal sealed record EditorColorChoice(string Name, string Hex);

/// <summary>
/// The editor background colour. Stored as a hex string in app_meta and applied by overriding the
/// <c>EditorBackgroundBrush</c> application resource; the text colour follows so the text stays readable.
/// </summary>
internal sealed partial class EditorColorSettingsViewModel(IAppMetaRepository appMeta, IDialogService dialogs, ILogSink log)
    : ViewModelBase(dialogs, log)
{
    private const string BACKGROUND_KEY = "EditorBackgroundBrush";
    private const string FOREGROUND_KEY = "EditorForegroundBrush";
    private const double LIGHT_LUMINANCE = 0.55;
    private static readonly Color _darkText = Color.FromRgb(0x1F, 0x23, 0x28);
    private static readonly Color _lightText = Color.FromRgb(0xE6, 0xE6, 0xE6);

    /// <summary>The presets; the first follows the day/night theme.</summary>
    public ObservableCollection<EditorColorChoice> Choices { get; } =
    [
        new("Theme default", string.Empty),
        new("Paper", "#FBFBFA"),
        new("Sepia", "#F4ECD8"),
        new("Mint", "#E8F5EC"),
        new("Sky", "#E8F0FA"),
        new("Slate", "#2B303B"),
        new("Midnight", "#121317"),
        new("Black", "#000000"),
        new("Forest", "#16231B")
    ];

    [ObservableProperty]
    public partial EditorColorChoice? SelectedChoice { get; set; }

    private ObservableCollection<FunctionColorItem>? _functionColors;

    /// <summary>The colour each line function gives its line's text.</summary>
    public ObservableCollection<FunctionColorItem> FunctionColors => _functionColors ??=
    [
        new(LineFunctions.TODO_NAME, "FunctionToDoBrush", ApplyFunctionColorsAsync),
        new(LineFunctions.IN_PROGRESS_NAME, "FunctionInProgressBrush", ApplyFunctionColorsAsync),
        new(LineFunctions.IN_REVIEW_NAME, "FunctionInReviewBrush", ApplyFunctionColorsAsync),
        new(LineFunctions.DONE_NAME, "FunctionDoneBrush", ApplyFunctionColorsAsync),
        new(LineFunctions.COMMENT_NAME, "FunctionCommentBrush", ApplyFunctionColorsAsync),
        new(LineFunctions.NOTE_NAME, "FunctionNoteBrush", ApplyFunctionColorsAsync)
    ];

    /// <summary>Monospaced fonts only: the editor lines text up in columns. The first installed name in each list wins.</summary>
    public IReadOnlyList<FontChoice> Fonts { get; } =
    [
        new("Default (Cascadia Mono)", EditorLook.DEFAULT_FONT),
        new("Consolas", "Consolas,monospace"),
        new("Courier New", "Courier New,monospace"),
        new("Lucida Console", "Lucida Console,monospace"),
        new("JetBrains Mono", "JetBrains Mono,Cascadia Mono,monospace"),
        new("Fira Code", "Fira Code,Cascadia Mono,monospace"),
        new("Source Code Pro", "Source Code Pro,Cascadia Mono,monospace"),
        new("DejaVu Sans Mono", "DejaVu Sans Mono,monospace")
    ];

    public IReadOnlyList<SpacingChoice> Spacings { get; } =
    [
        new("Compact", 1.0),
        new("Normal", 1.2),
        new("Relaxed", 1.45),
        new("Airy", 1.7)
    ];

    [ObservableProperty]
    public partial FontChoice? SelectedFont { get; set; }

    [ObservableProperty]
    public partial SpacingChoice? SelectedSpacing { get; set; }

    [ObservableProperty]
    public partial bool HighlightCurrentLine { get; set; } = true;

    /// <summary>Tab widths offered: spaces per Tab press.</summary>
    public IReadOnlyList<int> IndentSizes { get; } = [2, 4, 8];

    [ObservableProperty]
    public partial int IndentSize { get; set; } = AppConstants.EDITOR_INDENTATION_SIZE;

    [ObservableProperty]
    public partial bool AutoIndent { get; set; } = true;

    partial void OnIndentSizeChanged(int value) => SaveLook();

    partial void OnAutoIndentChanged(bool value) => SaveLook();

    [ObservableProperty]
    public partial bool AutoClose { get; set; } = true;

    partial void OnAutoCloseChanged(bool value) => SaveLook();

    partial void OnSelectedFontChanged(FontChoice? value) => SaveLook();

    partial void OnSelectedSpacingChanged(SpacingChoice? value) => SaveLook();

    partial void OnHighlightCurrentLineChanged(bool value) => SaveLook();

    private void SaveLook()
    {
        if (_suppress)
        {
            return;
        }

        EditorLookPreferences look = new()
        {
            FontFamily = SelectedFont?.Value,
            LineSpacing = SelectedSpacing?.Value ?? EditorLook.DEFAULT_LINE_SPACING,
            HighlightCurrentLine = HighlightCurrentLine,
            IndentSize = IndentSize,
            AutoIndent = AutoIndent,
            AutoClose = AutoClose
        };
        EditorLook.SetIndent(look.IndentSize, look.AutoIndent, look.AutoClose);
        EditorLook.Set(look.FontFamily, look.LineSpacing, look.HighlightCurrentLine);
        _ = ExecuteGuardedAsync(
            () => appMeta.SetJsonAsync(AppConstants.META_KEY_EDITOR_LOOK, look, CancellationToken.None),
            nameof(SaveLook));
    }

    /// <summary>Saves and applies every function colour typed in; a blank one goes back to the theme's.</summary>
    [RelayCommand]
    private Task ApplyFunctionColorsAsync() => ExecuteGuardedAsync(
        async () =>
        {
            Dictionary<string, string> saved = [];
            foreach (var item in FunctionColors)
            {
                var hex = (item.Hex ?? string.Empty).Trim();
                if (hex.Length > 0 && !Color.TryParse(hex, out _))
                {
                    ErrorText = $"{item.Name}: use a colour like #4EC27A.";
                    return;
                }

                if (hex.Length > 0)
                {
                    saved[item.ResourceKey] = hex;
                }
            }

            ErrorText = null;
            ApplyFunctionColors(saved);
            await appMeta.SetJsonAsync(AppConstants.META_KEY_FUNCTION_COLORS, saved, CancellationToken.None);
        },
        nameof(ApplyFunctionColorsAsync));

    [RelayCommand]
    private Task ResetFunctionColorsAsync() => ExecuteGuardedAsync(
        async () =>
        {
            foreach (var item in FunctionColors)
            {
                item.Hex = string.Empty;
            }

            await ApplyFunctionColorsAsync();
        },
        nameof(ResetFunctionColorsAsync));

    private void ApplyFunctionColors(IReadOnlyDictionary<string, string> colors)
    {
        var resources = Application.Current?.Resources;
        if (resources == null)
        {
            return;
        }

        foreach (var item in FunctionColors)
        {
            if (colors.TryGetValue(item.ResourceKey, out var hex) && Color.TryParse(hex, out var color))
            {
                resources[item.ResourceKey] = new SolidColorBrush(color);
            }
            else
            {
                resources.Remove(item.ResourceKey);
            }
        }
    }

    /// <summary>A custom colour, typed as #RRGGBB.</summary>
    [ObservableProperty]
    public partial string CustomHex { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    /// <summary>Reads the saved colour and applies it. Called once at start-up.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var saved = await appMeta.GetAsync(AppConstants.META_KEY_EDITOR_BACKGROUND, cancellationToken) ?? string.Empty;
        Apply(saved);
        CustomHex = saved;
        _suppress = true;
        SelectedChoice = Choices.FirstOrDefault(choice => string.Equals(choice.Hex, saved, StringComparison.OrdinalIgnoreCase));
        _suppress = false;

        var functionColors = await appMeta.GetJsonAsync<Dictionary<string, string>>(AppConstants.META_KEY_FUNCTION_COLORS, cancellationToken) ?? [];
        foreach (var item in FunctionColors)
        {
            item.Hex = functionColors.TryGetValue(item.ResourceKey, out var hex) ? hex : string.Empty;
        }

        ApplyFunctionColors(functionColors);

        var look = await appMeta.GetJsonAsync<EditorLookPreferences>(AppConstants.META_KEY_EDITOR_LOOK, cancellationToken) ?? new();
        _suppress = true;
        SelectedFont = Fonts.FirstOrDefault(font => string.Equals(font.Value, look.FontFamily, StringComparison.Ordinal)) ?? Fonts[0];
        SelectedSpacing = Spacings.OrderBy(spacing => Math.Abs(spacing.Value - look.LineSpacing)).First();
        HighlightCurrentLine = look.HighlightCurrentLine;
        IndentSize = IndentSizes.Contains(look.IndentSize) ? look.IndentSize : AppConstants.EDITOR_INDENTATION_SIZE;
        AutoIndent = look.AutoIndent;
        AutoClose = look.AutoClose;
        EditorLook.SetIndent(IndentSize, AutoIndent, AutoClose);
        _suppress = false;
        EditorLook.Set(SelectedFont.Value, SelectedSpacing.Value, HighlightCurrentLine);
    }

    private bool _suppress;

    partial void OnSelectedChoiceChanged(EditorColorChoice? value)
    {
        if (_suppress || value == null)
        {
            return;
        }

        CustomHex = value.Hex;
        _ = ExecuteGuardedAsync(() => SaveAsync(value.Hex), nameof(OnSelectedChoiceChanged));
    }

    [RelayCommand]
    private Task ApplyCustomAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var hex = (CustomHex ?? string.Empty).Trim();
            if (hex.Length > 0 && !Color.TryParse(hex, out _))
            {
                ErrorText = "Use a colour like #1E1E1E.";
                return;
            }

            ErrorText = null;
            await SaveAsync(hex);
        },
        nameof(ApplyCustomAsync));

    private async Task SaveAsync(string hex)
    {
        Apply(hex);
        await appMeta.SetAsync(AppConstants.META_KEY_EDITOR_BACKGROUND, hex, CancellationToken.None);
    }

    private static void Apply(string hex)
    {
        var resources = Application.Current?.Resources;
        if (resources == null)
        {
            return;
        }

        if (string.IsNullOrEmpty(hex) || !Color.TryParse(hex, out var color))
        {
            resources.Remove(BACKGROUND_KEY);
            resources.Remove(FOREGROUND_KEY);
            return;
        }

        var luminance = ((0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B)) / byte.MaxValue;
        resources[BACKGROUND_KEY] = new SolidColorBrush(color);
        resources[FOREGROUND_KEY] = new SolidColorBrush(luminance > LIGHT_LUMINANCE ? _darkText : _lightText);
    }
}
