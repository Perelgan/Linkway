using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class CoreVersionPicker : UserControl
{
    public event RoutedEventHandler? FindRequested;
    public event RoutedEventHandler? InstallRequested;
    public event SelectionChangedEventHandler? BuildChanged;

    public CoreVersionPicker() => InitializeComponent();
    private void FindClicked(object sender, RoutedEventArgs args) => FindRequested?.Invoke(this, args);
    private void InstallClicked(object sender, RoutedEventArgs args) => InstallRequested?.Invoke(this, args);
    private void SelectionChanged(object sender, SelectionChangedEventArgs args) => BuildChanged?.Invoke(this, args);
}
