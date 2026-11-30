namespace VPNDesktop;

internal sealed class CoreStartupDiagnostics
{
    private string? hint;
    internal string? Hint => Volatile.Read(ref hint);

    internal void Observe(string? line)
    {
        if (line is null || !(line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("fail", StringComparison.OrdinalIgnoreCase) || line.Contains("timeout", StringComparison.OrdinalIgnoreCase)))
            return;
        string? known = Classify(line);
        if (known is not null)
            Volatile.Write(ref hint, known);
    }

    // Only fixed descriptions survive; never retain a raw log line or provider credentials.
    internal static string? Classify(string line)
    {
        if (line.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
            return "Windows отказала ядру в доступе. Для TUN нужны права администратора.";
        bool tun = line.Contains("tun", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("adapter", StringComparison.OrdinalIgnoreCase);
        if (tun && line.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase))
            return "Windows не нашла компонент при настройке TUN. Перезапустите Windows и проверьте драйвер Wintun.";
        if (tun && (line.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("already in use", StringComparison.OrdinalIgnoreCase)))
            return "TUN-адаптер уже существует или занят другим процессом. Закройте прежний VPN-сеанс.";
        if (line.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Only one usage of each socket", StringComparison.OrdinalIgnoreCase))
            return "Служебный порт ядра занят. Повторите подключение.";
        return null;
    }
}
