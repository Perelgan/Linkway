namespace VPNDesktop;

internal interface IAlternativeCore : IAsyncDisposable
{
    bool Exited { get; }
    int Port { get; }
    CoreKind Kind { get; }
    string Version { get; }
    Task<(long Download, long Upload, ActiveConnection[] Connections)> GetTrafficAsync(CancellationToken token);
    Task<int?> CheckMainRouteAsync(CancellationToken token);
}
