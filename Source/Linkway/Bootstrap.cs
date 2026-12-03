using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Linkway;

internal static class Bootstrap
{
    [STAThread]
    private static void Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += ResolveLanguageAssembly;
        if (args is ["--version"])
        {
            Console.WriteLine("Linkway " + GitHubUpdates.InstalledRelease);
            return;
        }
        bool serverCheckWorker = string.Equals(Path.GetFileName(Environment.ProcessPath),
            DirectServerCheck.ExecutableName, StringComparison.OrdinalIgnoreCase);
        if (serverCheckWorker || args is [DirectServerCheck.Argument])
        {
            if (!serverCheckWorker || args is not [DirectServerCheck.Argument])
                return;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
                DirectServerCheck.RunWorkerAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), deadline.Token)
                    .GetAwaiter().GetResult();
            }
            catch { Environment.ExitCode = 1; }
            return;
        }
        if (args is [WindowsVpnStartup.ConfigureArgument, string sid, "enable" or "disable"])
        {
            try { WindowsVpnStartup.Configure(sid, args[2] == "enable"); }
            catch (Exception) { Environment.ExitCode = 1; }
            return;
        }
        if (args is [HostProtocol.Argument])
        {
            if (HostRuntime.IsSnapshot(AppContext.BaseDirectory))
                VpnSessionHost.Run();
            return;
        }
        if (args is [UpdateGuardClient.Argument, string corePath, string pipeName])
        {
            if (string.Equals(Path.GetFileName(Environment.ProcessPath), UpdateGuardClient.Executable, StringComparison.OrdinalIgnoreCase) &&
                UpdateGuardServer.ValidTarget(AppContext.BaseDirectory, corePath, pipeName))
            {
                try { UpdateGuardServer.RunAsync(AppContext.BaseDirectory, corePath, pipeName).GetAwaiter().GetResult(); }
                catch { Environment.ExitCode = 1; }
            }
            return;
        }
        BrandingMigration.Run();
        RunApplication();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunApplication()
    {
        new App().Run();
    }

    private static Assembly? ResolveLanguageAssembly(AssemblyLoadContext context, AssemblyName request)
    {
        if (request.Name is not { } name || !name.EndsWith(".resources", StringComparison.Ordinal)
            || Path.GetFileName(name) != name || string.IsNullOrEmpty(request.CultureName))
            return null;

        string culture = CultureInfo.GetCultureInfo(request.CultureName).Name;
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Languages", culture, name + ".dll"));
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    }
}
