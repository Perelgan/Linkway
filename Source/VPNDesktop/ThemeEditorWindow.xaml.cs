using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace VPNDesktop;

public partial class ThemeEditorWindow : Window
{
    private readonly Action<AppearanceOptions> preview;
    private readonly AppearanceOptions original;
    private bool ready;
    internal AppearanceOptions Draft { get; private set; }

    internal ThemeEditorWindow(ResourceDictionary resources, AppearanceOptions options, Action<AppearanceOptions> preview)
    {
        this.preview = preview;
        original = options.Normalize();
        Draft = original;
        InitializeComponent();
        Resources.MergedDictionaries.Add(resources);
        MaxHeight = SystemParameters.WorkArea.Height;
        LoadDraft();
        SourceInitialized += (_, _) => UpdateTitleBar();
        Closed += (_, _) => { if (DialogResult != true) preview(original); };
    }

    private void LoadDraft()
    {
        ready = false;
        foreach (var button in ModeChoices.Children.OfType<RadioButton>())
            button.IsChecked = (string)button.Tag == Draft.Mode.ToString();
        foreach (var button in MenuChoices.Children.OfType<RadioButton>())
            button.IsChecked = (string)button.Tag == Draft.Menu.ToString();
        IconsOnlyToggle.IsChecked = Draft.IconsOnly;
        AccentHex.Text = Draft.Accent ?? "";
        GlassToggle.IsChecked = Draft.Glass;
        PanelOpacitySlider.Value = Draft.PanelOpacity;
        BackgroundDimSlider.Value = Draft.BackgroundDim;
        GlassToggle.IsEnabled = WindowBackdrop.Supported;
        GlassNote.Text = WindowBackdrop.Supported
            ? "Системное размытие Windows 11. Текст и значки остаются чёткими."
            : "Размытие и полупрозрачные панели доступны в Windows 11.";
        ready = true;
        RefreshDraft();
    }

    private void OptionChanged(object sender, RoutedEventArgs args) => RefreshDraft();
    private void EffectChanged(object sender, RoutedPropertyChangedEventArgs<double> args) => RefreshDraft();
    private void AccentChanged(object sender, TextChangedEventArgs args) => RefreshDraft();

    private void RefreshDraft()
    {
        if (!ready)
            return;
        string accent = AccentHex.Text.Trim();
        bool valid = accent.Length == 0 || AppearanceOptions.TryAccent(accent, out _);
        ValidationMessage.Text = valid ? "" : "Укажите цвет в формате #RRGGBB, например #78DFC0.";
        ValidationMessage.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        AcceptThemeButton.IsEnabled = valid;
        if (!valid)
            return;
        Draft = new AppearanceOptions
        {
            Mode = Enum.Parse<AppearanceMode>((string)ModeChoices.Children.OfType<RadioButton>().First(button => button.IsChecked == true).Tag),
            Menu = Enum.Parse<MenuPosition>((string)MenuChoices.Children.OfType<RadioButton>().First(button => button.IsChecked == true).Tag),
            IconsOnly = IconsOnlyToggle.IsChecked == true, Accent = accent.Length == 0 ? null : accent,
            Glass = GlassToggle.IsChecked == true && WindowBackdrop.Supported,
            PanelOpacity = (int)PanelOpacitySlider.Value, BackgroundDim = (int)BackgroundDimSlider.Value
        }.Normalize();
        foreach (var swatch in AccentChoices.Children.OfType<RadioButton>())
            swatch.IsChecked = string.Equals(swatch.Tag as string, Draft.Accent, StringComparison.OrdinalIgnoreCase);
        GlassControls.IsEnabled = Draft.Glass;
        GlassControls.Opacity = Draft.Glass ? 1 : 0.5;
        OpacityValue.Text = $"{Draft.PanelOpacity}%";
        DimValue.Text = $"{Draft.BackgroundDim}%";
        preview(Draft);
        UpdateTitleBar();
    }

    private void UpdateTitleBar() => WindowBackdrop.Apply(this, false,
        ((SolidColorBrush)FindResource("Ink")).Color.R < 128);

    private void PresetAccent(object sender, RoutedEventArgs args)
    {
        if (ready && sender is RadioButton { Tag: string color })
            AccentHex.Text = color;
    }

    private void DefaultAccent(object sender, RoutedEventArgs args) => AccentHex.Clear();

    private void PickAccent(object sender, RoutedEventArgs args)
    {
        using var picker = new System.Windows.Forms.ColorDialog { FullOpen = true };
        if (AppearanceOptions.TryAccent(Draft.Accent, out Color color))
            picker.Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        if (picker.ShowDialog(new DialogOwner(new WindowInteropHelper(this).Handle)) == System.Windows.Forms.DialogResult.OK)
            AccentHex.Text = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
    }

    private sealed record DialogOwner(nint Handle) : System.Windows.Forms.IWin32Window;

    private void ResetTheme(object sender, RoutedEventArgs args)
    {
        Draft = new();
        LoadDraft();
    }

    private void AcceptTheme(object sender, RoutedEventArgs args)
    {
        RefreshDraft();
        if (AcceptThemeButton.IsEnabled)
            DialogResult = true;
    }
}
