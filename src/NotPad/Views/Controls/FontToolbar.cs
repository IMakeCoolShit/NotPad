using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using NotPad.Core;
using NotPad.Core.Notes;
using NotPad.Services;

namespace NotPad.Views.Controls;

/// <summary>A font the toolbar offers: its shown name and family (null is the editor's own font).</summary>
internal sealed record FontPick(string Name, string? Family);

/// <summary>
/// The formatting bar's font group: font and size for the selected text, or for the caret's whole line when nothing is
/// selected, plus smaller / larger / clear. It shows the font where the caret is and follows it as it moves.
/// </summary>
internal sealed class FontToolbar : StackPanel
{
    private const string DEFAULT_FONT_NAME = "Default";

    /// <summary>The sizes offered, in points at the default zoom; A-/A+ step through them.</summary>
    private static readonly double[] _sizes = [8, 9, 10, 11, 12, 13, 14, 16, 18, 20, 24, 28, 32, 36, 48, 64, 72, 96];

    private readonly ComboBox _fontChoice;
    private readonly ComboBox _sizeChoice;
    private readonly List<FontPick> _fonts;
    private HugeEditor? _editor;

    /// <summary>True while the pickers are being set from the caret, so that is not taken for a pick.</summary>
    private bool _syncing;

    public FontToolbar()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 2;

        _fonts = [new FontPick(DEFAULT_FONT_NAME, null)];
        _fonts.AddRange(FontManager.Current.SystemFonts
            .Select(family => family.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => new FontPick(name, name)));

        _fontChoice = new ComboBox
        {
            Name = "FormatFontChoice",
            MinWidth = 160,
            MaxWidth = 220,
            MaxDropDownHeight = 420,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = _fonts,
            ItemTemplate = new FuncDataTemplate<FontPick>((pick, _) => new TextBlock
            {
                Text = pick?.Name,
                FontFamily = new FontFamily(pick?.Family ?? EditorLook.FontFamily)
            })
        };
        ToolTip.SetTip(_fontChoice, "Font of the selected text, or of the caret's line when nothing is selected");
        _fontChoice.SelectionChanged += OnFontPicked;

        _sizeChoice = new ComboBox
        {
            Name = "FormatSizeChoice",
            MinWidth = 64,
            MaxDropDownHeight = 420,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = _sizes.Select(size => size.ToString(CultureInfo.InvariantCulture)).ToList()
        };
        ToolTip.SetTip(_sizeChoice, "Size of the selected text, or of the caret's line when nothing is selected");
        _sizeChoice.SelectionChanged += OnSizePicked;

        Children.Add(_fontChoice);
        Children.Add(_sizeChoice);
        Children.Add(MakeButton("A−", "Smaller text (selection, or the caret's line)", () => StepSize(-1), 11));
        Children.Add(MakeButton("A+", "Larger text (selection, or the caret's line)", () => StepSize(1), 13));
        Children.Add(MakeButton("A̸", "Clear fonts (selection, or the caret's line)", ClearFonts, 13));
        IsEnabled = false;
    }

    /// <summary>The editor the group acts on and follows.</summary>
    public HugeEditor? Editor
    {
        get => _editor;
        set
        {
            if (_editor != null)
            {
                _editor.CaretMoved -= OnEditorStateChanged;
                _editor.ViewChanged -= OnEditorStateChanged;
            }

            _editor = value;
            if (_editor != null)
            {
                _editor.CaretMoved += OnEditorStateChanged;
                _editor.ViewChanged += OnEditorStateChanged;
            }

            Refresh();
        }
    }

    /// <summary>Shows the font at the caret.</summary>
    public void Refresh()
    {
        _syncing = true;
        try
        {
            IsEnabled = _editor?.CanFormat == true;
            var font = _editor?.FontAtCaret() ?? default;
            _fontChoice.SelectedItem = string.IsNullOrEmpty(font.Family)
                ? _fonts[0]
                : _fonts.FirstOrDefault(pick => string.Equals(pick.Family, font.Family, StringComparison.OrdinalIgnoreCase));
            var size = font.Size ?? AppConstants.DEFAULT_EDITOR_FONT_SIZE;
            var index = Array.FindIndex(_sizes, candidate => Math.Abs(candidate - size) < 0.01);
            _sizeChoice.SelectedIndex = index;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnEditorStateChanged(object? sender, EventArgs e) => Refresh();

    private void OnFontPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _editor == null || _fontChoice.SelectedItem is not FontPick pick)
        {
            return;
        }

        // "Default" is said explicitly (an empty family), so it also undoes a line font on the selected words.
        _editor.ApplyFont(new FontSpec(pick.Family ?? string.Empty, null));
        _editor.Focus();
        Refresh();
    }

    private void OnSizePicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _editor == null || _sizeChoice.SelectedIndex < 0)
        {
            return;
        }

        _editor.ApplyFont(new FontSpec(null, _sizes[_sizeChoice.SelectedIndex]));
        _editor.Focus();
        Refresh();
    }

    private void StepSize(int direction)
    {
        if (_editor == null)
        {
            return;
        }

        var current = _editor.FontAtCaret().Size ?? AppConstants.DEFAULT_EDITOR_FONT_SIZE;
        var next = direction > 0
            ? _sizes.FirstOrDefault(size => size > current + 0.01, _sizes[^1])
            : _sizes.LastOrDefault(size => size < current - 0.01, _sizes[0]);
        _editor.ApplyFont(new FontSpec(null, next));
        Refresh();
    }

    private void ClearFonts()
    {
        _editor?.ClearFont();
        Refresh();
    }

    private static Button MakeButton(string glyph, string tip, Action action, double fontSize)
    {
        var button = new Button
        {
            Focusable = false,
            Content = new TextBlock { Text = glyph, FontSize = fontSize, FontWeight = FontWeight.SemiBold }
        };
        button.Classes.Add("toolbar");
        button.Classes.Add("glyph");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }
}
