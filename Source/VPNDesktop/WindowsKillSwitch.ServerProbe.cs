using System.Runtime.InteropServices;

namespace VPNDesktop;

internal sealed partial class WindowsKillSwitch
{
    // The probe has its own executable identity. Never permit the UI or the session host.
    public IDisposable AllowServerProbe(string executable)
    {
        Check(FwpmGetAppIdFromFileName0(executable, out IntPtr appId), "определить процесс проверки серверов");
        try
        {
            ulong[] filters = [];
            Transaction(() => filters = Layers.Select(layer => AddFilter(layer.Key, Permit, 15,
                new Condition(ApplicationId, Equal, new(ByteBlob, appId)))).ToArray());
            return new ProbePermission(this, filters);
        }
        finally { FwpmFreeMemory0(ref appId); }
    }

    private sealed class ProbePermission(WindowsKillSwitch owner, ulong[] filters) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            owner.Transaction(() =>
            {
                foreach (ulong filter in filters)
                    Check(FwpmFilterDeleteById0(owner.engine, filter), "завершить разрешение проверки серверов");
            });
            disposed = true;
        }
    }
}
