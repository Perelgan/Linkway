using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace VPNDesktop;

public sealed class TransientMessage : TextBlock
{
    private readonly DispatcherTimer expiry = new(DispatcherPriority.Background);
    private bool busy;
    internal TimeSpan AutoHideDelay { get; set; } = TimeSpan.FromSeconds(6);

    internal bool IsBusy
    {
        get => busy;
        set
        {
            if (busy == value) return;
            busy = value;
            RestartExpiry();
        }
    }

    static TransientMessage() => TextProperty.OverrideMetadata(typeof(TransientMessage),
        new FrameworkPropertyMetadata("", (sender, _) => ((TransientMessage)sender).RestartExpiry()));

    public TransientMessage()
    {
        expiry.Tick += (_, _) => { expiry.Stop(); Text = ""; };
        Loaded += (_, _) => RestartExpiry();
        Unloaded += (_, _) => expiry.Stop();
    }

    private void RestartExpiry()
    {
        // A dependency-property callback can run while the base constructor is initializing.
        if (expiry is null) return;
        expiry.Stop();
        if (!busy && !string.IsNullOrEmpty(Text))
        {
            expiry.Interval = AutoHideDelay;
            expiry.Start();
        }
    }
}
