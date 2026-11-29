using System.ComponentModel;

namespace VPNDesktop;

internal enum ServerStatusDisplay { Ping, Availability, Dots, Signal }

internal enum ServerCheckState
{
    None,
    Queued,
    Testing,
    Available,
    Unavailable,
    Unsupported,
    Error
}

internal sealed class ServerChoice(Profile source, Node node) : INotifyPropertyChanged
{
    public Profile Source { get; set; } = source;
    public Node Node { get; } = node;
    public string ProtocolLabel => Node.Type switch
    {
        "Vless" => "VLESS",
        "Vmess" => "VMess",
        "Tuic" => "TUIC",
        "Socks5" => "SOCKS5",
        _ => Node.Type
    };
    public ServerCheckState CheckState { get; private set; }
    private int delay;
    private bool isConnected;
    private ServerStatusDisplay display;
    public int? Latency => CheckState == ServerCheckState.Available ? delay : null;

    public ServerStatusDisplay Display
    {
        get => display;
        set
        {
            value = Enum.IsDefined(value) ? value : ServerStatusDisplay.Ping;
            if (display == value) return;
            display = value;
            NotifyStatus();
        }
    }

    public bool ShowQuality => CheckState == ServerCheckState.Available && Display is ServerStatusDisplay.Dots or ServerStatusDisplay.Signal;
    public bool SignalBars => Display == ServerStatusDisplay.Signal;
    public int SignalLevel => Latency switch { <= 100 => 4, <= 200 => 3, <= 350 => 2, not null => 1, _ => 0 };
    public string StatusDescription => CheckState == ServerCheckState.Available
        ? $"Доступен · TCP-задержка {delay} мс. {SignalLevel} из 4: чем ниже задержка, тем больше отметок. Это не замер скорости загрузки."
        : StatusText;

    public bool IsConnected
    {
        get => isConnected;
        set
        {
            if (isConnected == value)
                return;
            isConnected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsConnected)));
        }
    }

    public string StatusText => CheckState switch
    {
        ServerCheckState.Queued => "В очереди",
        ServerCheckState.Testing => "Проверка…",
        ServerCheckState.Available => Display == ServerStatusDisplay.Availability ? "Доступен" : $"{delay} мс",
        ServerCheckState.Unavailable => "Нет ответа",
        ServerCheckState.Unsupported => "Без TCP-замера",
        ServerCheckState.Error => "Ошибка проверки",
        _ => "—"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetCheckState(ServerCheckState state, int delayMs = 0)
    {
        CheckState = state;
        delay = delayMs;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckState)));
        NotifyStatus();
    }

    private void NotifyStatus()
    {
        foreach (string name in new[] { nameof(StatusText), nameof(StatusDescription), nameof(Latency), nameof(ShowQuality), nameof(SignalBars), nameof(SignalLevel) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
