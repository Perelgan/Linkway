using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace VPNDesktop;

// A hidden top-level window remains discoverable while the main window is in the tray.
// This channel accepts only an activation signal, including across elevation levels.
internal sealed class ExistingInstanceActivation : IDisposable
{
    private static readonly uint Message = RegisterWindowMessage("Linkway.Activate.v1");
    private readonly HwndSource source;

    internal ExistingInstanceActivation(string user, Action activate)
    {
        if (Message == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        source = new HwndSource(new HwndSourceParameters(WindowName(user))
        {
            WindowStyle = 0, Width = 0, Height = 0
        });
        source.AddHook(OnMessage);
        // Permit this payload-free message from a normal launcher to an elevated UI.
        if (!ChangeWindowMessageFilterEx(source.Handle, Message, 1, IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            source.Dispose();
            throw new Win32Exception(error);
        }

        IntPtr OnMessage(IntPtr handle, int message, IntPtr key, IntPtr data, ref bool handled)
        {
            if ((uint)message != Message || key != IntPtr.Zero || data != IntPtr.Zero)
                return IntPtr.Zero;
            source.Dispatcher.BeginInvoke(activate);
            handled = true;
            return (IntPtr)1;
        }
    }

    internal static bool TryActivate(string user)
    {
        // The second process can reach the mutex before the first creates its window.
        var elapsed = Stopwatch.StartNew();
        do
        {
            IntPtr window = FindWindow(null, WindowName(user));
            if (window != IntPtr.Zero)
            {
                GetWindowThreadProcessId(window, out uint process);
                if (process != 0)
                    AllowSetForegroundWindow(process);
                return SendMessageTimeout(window, Message, IntPtr.Zero, IntPtr.Zero,
                    0x0002, 1000, out var result) != IntPtr.Zero && result == (IntPtr)1;
            }
            Thread.Sleep(50);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(2));
        return false;
    }

    private static string WindowName(string user) => "Linkway.Activation.v1." + user;

    public void Dispose() => source.Dispose();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint process);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr changeFilter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr key, IntPtr data,
        uint flags, uint timeout, out IntPtr result);
}
