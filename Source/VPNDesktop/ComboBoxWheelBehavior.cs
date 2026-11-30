using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VPNDesktop;

internal static class ComboBoxWheelBehavior
{
    public static readonly DependencyProperty ScrollPageWhenClosedProperty = DependencyProperty.RegisterAttached(
        "ScrollPageWhenClosed", typeof(bool), typeof(ComboBoxWheelBehavior), new PropertyMetadata(false, Changed));

    public static bool GetScrollPageWhenClosed(DependencyObject target) => (bool)target.GetValue(ScrollPageWhenClosedProperty);
    public static void SetScrollPageWhenClosed(DependencyObject target, bool value) => target.SetValue(ScrollPageWhenClosedProperty, value);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ComboBox combo) return;
        if ((bool)args.OldValue) combo.PreviewMouseWheel -= ScrollParent;
        if ((bool)args.NewValue) combo.PreviewMouseWheel += ScrollParent;
    }

    private static void ScrollParent(object sender, MouseWheelEventArgs args)
    {
        if (sender is not ComboBox { IsDropDownOpen: false } combo) return;
        // Stop WPF from promoting this preview into ComboBox's selection handler.
        // Re-route the wheel outside the selector so the enclosing page still scrolls.
        args.Handled = true;
        if (VisualTreeHelper.GetParent(combo) is UIElement parent)
            parent.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
            { RoutedEvent = Mouse.MouseWheelEvent, Source = parent });
    }
}
