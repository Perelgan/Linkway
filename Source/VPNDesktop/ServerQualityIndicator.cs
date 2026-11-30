using System.Windows;
using System.Windows.Media;

namespace VPNDesktop;

public sealed class ServerQualityIndicator : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(int), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UseBarsProperty = DependencyProperty.Register(
        nameof(UseBars), typeof(bool), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InactiveForegroundProperty = DependencyProperty.Register(
        nameof(InactiveForeground), typeof(Brush), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush InactiveForeground { get => (Brush)GetValue(InactiveForegroundProperty); set => SetValue(InactiveForegroundProperty, value); }
    public int Level { get => (int)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public bool UseBars { get => (bool)GetValue(UseBarsProperty); set => SetValue(UseBarsProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(UseBars ? 20 : 32, 18);

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        for (int index = 0; index < 4; index++)
        {
            bool active = index < Level;
            Brush brush = active ? Foreground : InactiveForeground;
            drawing.PushOpacity(active ? 1 : 0.35);
            if (UseBars)
            {
                double height = 4 * (index + 1);
                // Compact cellular bars share a baseline and rise from left to right.
                drawing.DrawRoundedRectangle(brush, null, new Rect(index * 5 + 1, 17 - height, 3, height), 0.5, 0.5);
            }
            else drawing.DrawEllipse(brush, null, new Point(index * 8 + 4, 9), 2.5, 2.5);
            drawing.Pop();
        }
    }
}
