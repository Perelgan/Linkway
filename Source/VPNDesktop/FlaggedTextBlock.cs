using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace VPNDesktop;

public sealed class FlaggedTextBlock : TextBlock
{
    private static readonly Regex Separators = new(@"(\s+[·→]\s+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string),
        typeof(FlaggedTextBlock), new PropertyMetadata("", (sender, _) => ((FlaggedTextBlock)sender).Rebuild()));

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    private void Rebuild()
    {
        Inlines.Clear();
        foreach (string part in Separators.Split(Label ?? ""))
        {
            var (flag, label) = CountryFlagLabelConverter.Split(part);
            if (flag is not null)
            {
                var image = new Image { Source = flag, Width = 18, Height = 12, Margin = new Thickness(0, 0, 4, 0) };
                Inlines.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center });
                Inlines.Add(new Run(label));
            }
            else Inlines.Add(new Run(part));
        }
    }
}
