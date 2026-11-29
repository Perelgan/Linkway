using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace VPNDesktop;

internal static class WindowBackdrop
{
    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    public static bool Apply(Window window, bool glass, bool light)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !Supported)
            return false;
        int dark = light ? 0 : 1;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        int backdrop = glass ? 3 : 1;
        var margins = new Margins { Left = glass ? -1 : 0 };
        if (DwmSetWindowAttribute(handle, 38, ref backdrop, sizeof(int)) < 0 || DwmExtendFrameIntoClientArea(handle, ref margins) < 0)
            return false;
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
            target.BackgroundColor = glass ? Colors.Transparent : SystemColors.WindowColor;
        return glass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint handle, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint handle, ref Margins margins);
}
