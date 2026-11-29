using System.Windows;
using System.Windows.Media;

namespace VPNDesktop;

public sealed class ServerQualityIndicator : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(int), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UseBarsProperty = DependencyProperty.Register(
        nameof(UseBars), typeof(bool), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(ServerQualityIndicator), new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public int Level { get => (int)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public bool UseBars { get => (bool)GetValue(UseBarsProperty); set => SetValue(UseBarsProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(32, 18);

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        for (int index = 0; index < 4; index++)
        {
            drawing.PushOpacity(index < Level ? 1 : 0.2);
            if (UseBars)
            {
                double height = 4 * (index + 1);
                drawing.DrawRoundedRectangle(Foreground, null, new Rect(index * 8 + 1, 17 - height, 5, height), 1, 1);
            }
            else drawing.DrawEllipse(Foreground, null, new Point(index * 8 + 4, 9), 2.5, 2.5);
            drawing.Pop();
        }
    }
}
