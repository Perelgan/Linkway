using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace VPNDesktop;

// Page cards fill the shorter column and move smoothly when their layout changes.
public sealed class SettingsColumns : Panel
{
    public static readonly DependencyProperty BalanceColumnsProperty = DependencyProperty.Register(
        nameof(BalanceColumns), typeof(bool), typeof(SettingsColumns),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public bool BalanceColumns { get => (bool)GetValue(BalanceColumnsProperty); set => SetValue(BalanceColumnsProperty, value); }

    private sealed class CardMotion(Transform original)
    {
        public readonly Transform Original = original;
        public readonly TranslateTransform Offset = new();
        public readonly TransformGroup Transform = new();
        public Point Position;
        public bool Arranged;
        public int Revision;
    }

    private readonly Dictionary<UIElement, CardMotion> cardMotions = [];
    private static readonly Duration MoveDuration = new(TimeSpan.FromMilliseconds(140));

    public SettingsColumns()
    {
        IsVisibleChanged += (_, args) =>
        {
            if (!(bool)args.NewValue)
                foreach (var motion in cardMotions.Values) ResetMotion(motion);
        };
    }

    private const double Gap = 16;
    private int ColumnCount(double width) => width >= 700 ? 2 : 1;
    private int PickColumn(UIElement child, int index, double[] heights)
    {
        int columns = heights.Length;
        if (columns == 1) return 0;
        if (child.ReadLocalValue(Grid.ColumnProperty) != DependencyProperty.UnsetValue)
            return Math.Clamp(Grid.GetColumn(child), 0, columns - 1);
        if (!BalanceColumns) return index % columns;
        int shortest = 0;
        for (int column = 1; column < columns; column++)
            if (heights[column] < heights[shortest]) shortest = column;
        return shortest;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int columns = ColumnCount(availableSize.Width);
        double width = Math.Max(0, (availableSize.Width - Gap * (columns - 1)) / columns);
        double[] heights = new double[columns];
        int visibleIndex = 0;
        for (int index = 0; index < InternalChildren.Count; index++)
        {
            UIElement child = InternalChildren[index];
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(width, double.PositiveInfinity));
            heights[PickColumn(child, visibleIndex++, heights)] += child.DesiredSize.Height + Gap;
        }
        return new Size(availableSize.Width, Math.Max(0, heights.Max() - Gap));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int columns = ColumnCount(finalSize.Width);
        double width = Math.Max(0, (finalSize.Width - Gap * (columns - 1)) / columns);
        double[] heights = new double[columns];
        int visibleIndex = 0;
        for (int index = 0; index < InternalChildren.Count; index++)
        {
            UIElement child = InternalChildren[index];
            if (child.Visibility == Visibility.Collapsed)
            {
                if (cardMotions.TryGetValue(child, out var hidden)) ResetMotion(hidden);
                continue;
            }
            int column = PickColumn(child, visibleIndex++, heights);
            var slot = new Rect(column * (width + Gap), heights[column], width, child.DesiredSize.Height);
            ArrangeCard(child, slot);
            heights[column] += child.DesiredSize.Height + Gap;
        }
        return finalSize;
    }

    private void ArrangeCard(UIElement child, Rect slot)
    {
        bool animate = BalanceColumns && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation;
        if (!cardMotions.TryGetValue(child, out var motion))
        {
            if (!BalanceColumns) { child.Arrange(slot); return; }
            motion = new(child.RenderTransform);
            motion.Transform.Children.Add(motion.Original);
            motion.Transform.Children.Add(motion.Offset);
            child.RenderTransform = motion.Transform;
            cardMotions.Add(child, motion);
        }

        // Keep the current visible position when an expansion or another click changes the destination.
        Point previous = motion.Position + new Vector(motion.Offset.X, motion.Offset.Y);
        bool moved = motion.Arranged && (motion.Position - slot.TopLeft).Length > 0.1;
        child.Arrange(slot);
        motion.Position = slot.TopLeft;
        if (!animate || !motion.Arranged)
        {
            ResetMotion(motion);
        }
        else if (moved)
        {
            motion.Revision++;
            AnimateOffset(TranslateTransform.XProperty, previous.X - slot.X);
            AnimateOffset(TranslateTransform.YProperty, previous.Y - slot.Y);
        }
        motion.Arranged = true;

        void AnimateOffset(DependencyProperty property, double from)
        {
            int revision = motion.Revision;
            motion.Offset.BeginAnimation(property, null);
            // Preserve the visible position before WPF samples the new animation's first tick.
            motion.Offset.SetValue(property, Math.Abs(from) > 0.1 ? from : 0d);
            if (Math.Abs(from) <= 0.1) return;
            var animation = new DoubleAnimation(from, 0, MoveDuration)
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            animation.Completed += (_, _) =>
            {
                if (motion.Revision != revision) return;
                motion.Offset.BeginAnimation(property, null);
                motion.Offset.SetValue(property, 0d);
            };
            motion.Offset.BeginAnimation(property, animation);
        }
    }

    private static void ResetMotion(CardMotion motion)
    {
        motion.Revision++;
        motion.Offset.BeginAnimation(TranslateTransform.XProperty, null);
        motion.Offset.BeginAnimation(TranslateTransform.YProperty, null);
        motion.Offset.X = motion.Offset.Y = 0;
        motion.Arranged = false;
    }

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        if (visualRemoved is UIElement child && cardMotions.Remove(child, out var motion))
        {
            ResetMotion(motion);
            if (ReferenceEquals(child.RenderTransform, motion.Transform)) child.RenderTransform = motion.Original;
        }
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
    }

}

// Reveal the content at its natural size instead of scaling text during expansion.
public sealed class SettingsReveal : Decorator
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(SettingsReveal), new PropertyMetadata(false, OpenChanged));
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(SettingsReveal),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    public SettingsReveal() => ClipToBounds = true;

    private static void OpenChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var reveal = (SettingsReveal)sender;
        double target = (bool)args.NewValue ? 1 : 0;
        double current = reveal.Progress;
        reveal.BeginAnimation(ProgressProperty, null);
        reveal.Progress = target;
        if (reveal.IsLoaded && reveal.IsVisible && SystemParameters.ClientAreaAnimation)
            reveal.BeginAnimation(ProgressProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(80))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null)
            return new Size();
        Child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        return new Size(Child.DesiredSize.Width, Child.DesiredSize.Height * Math.Clamp(Progress, 0, 1));
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        Child?.Arrange(new Rect(0, 0, arrangeSize.Width, Child.DesiredSize.Height));
        return arrangeSize;
    }
}

// Both the dashboard and settings use the same animated radio-button selector.
public sealed class ModeSwitchPanel : Grid
{
    public static readonly DependencyProperty SegmentCountProperty = DependencyProperty.Register(
        nameof(SegmentCount), typeof(int), typeof(ModeSwitchPanel),
        new FrameworkPropertyMetadata(2, (owner, _) => ((ModeSwitchPanel)owner).UpdateColumns()),
        value => value is int count && count >= 2);
    public int SegmentCount
    {
        get => (int)GetValue(SegmentCountProperty);
        set => SetValue(SegmentCountProperty, value);
    }
    private readonly Border indicator;
    private readonly TranslateTransform slide = new();

    public ModeSwitchPanel()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition());
        indicator = new Border
        {
            CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Margin = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false, RenderTransform = slide
        };
        indicator.SetResourceReference(Border.BackgroundProperty, "Selected");
        indicator.SetResourceReference(Border.BorderBrushProperty, "SelectionLine");
        SetColumnSpan(indicator, 2);
        Children.Add(indicator);
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(SelectionChanged));
        Loaded += (_, _) => PositionIndicator(false);
        SizeChanged += (_, _) => PositionIndicator(false);
    }

    private void SelectionChanged(object sender, RoutedEventArgs args) => PositionIndicator(IsLoaded && IsVisible);

    private void UpdateColumns()
    {
        ColumnDefinitions.Clear();
        for (int index = 0; index < SegmentCount; index++)
            ColumnDefinitions.Add(new ColumnDefinition());
        SetColumnSpan(indicator, SegmentCount);
        PositionIndicator(false);
    }

    private void PositionIndicator(bool animate)
    {
        var selected = Children.OfType<RadioButton>().FirstOrDefault(button => button.IsChecked == true);
        indicator.Visibility = selected is null ? Visibility.Hidden : Visibility.Visible;
        indicator.Width = Math.Max(0, ActualWidth / SegmentCount - 8);
        double target = selected is null ? 0 : GetColumn(selected) * ActualWidth / SegmentCount;
        double current = slide.X;
        slide.BeginAnimation(TranslateTransform.XProperty, null);
        slide.X = target;
        if (animate && SystemParameters.ClientAreaAnimation && Math.Abs(current - target) > 0.1)
            slide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(90))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
    }
}
