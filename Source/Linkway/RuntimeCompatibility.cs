using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Linkway;

internal sealed record RuntimeStamp(string Fingerprint, string Directory, string AppVersion)
{
    public string CorePath(CoreKind core) => Path.Combine(Directory, RuntimeCompatibility.Executable(core));
}

internal static class RuntimeCompatibility
{
    internal static bool SupportsPreparedStartup(string version) => UpdateVersion.Parse(version) is { } parsed &&
        parsed.CompareTo(UpdateVersion.Parse("1.6-beta.2")) >= 0;

    // Bump these for configuration or network protection changes requiring a fresh host.
    // UI changes do not affect runtime compatibility; core/driver changes are hashed.
    internal static string Revision(CoreKind core) => core switch
    {
        CoreKind.Mihomo => "mihomo-config-3-network-control-1-lan-1",
        CoreKind.SingBox => "sing-box-config-2-network-control-1-lan-1",
        CoreKind.Xray => "xray-config-2-network-control-1-lan-1",
        _ => throw new IOException("Неизвестное ядро VPN.")
    };

    internal static string Executable(CoreKind core) => core switch
    {
        CoreKind.Mihomo => "mihomo.exe", CoreKind.SingBox => SingBoxInstallation.ExecutableName,
        CoreKind.Xray => XrayInstallation.ExecutableName, _ => throw new IOException("Неизвестное ядро VPN.")
    };

    internal static string SelectedDirectory(CoreKind core) => core switch
    {
        CoreKind.Mihomo => Path.GetDirectoryName(MihomoVersions.Active.Executable)!,
        CoreKind.SingBox => Path.GetDirectoryName(SingBoxInstallation.Executable)!,
        CoreKind.Xray => XrayInstallation.DirectoryPath,
        _ => throw new IOException("Неизвестное ядро VPN.")
    };

    internal static RuntimeStamp Read(string directory, CoreKind core, bool tun, bool legacy = false)
    {
        string assembly = Path.Combine(directory, "Linkway.dll");
        if (!File.Exists(assembly)) assembly = Path.Combine(directory, "VPNDesktop.dll");
        string version = File.Exists(assembly) ? FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.Split('+')[0] ?? "" : "";
        string revision = legacy ? LegacyRevision(version, core) : Revision(core);
        return new(Fingerprint(directory, core, tun, revision), Path.GetFullPath(directory), version);
    }

    internal static string Desired(CoreKind core, bool tun) => Fingerprint(SelectedDirectory(core), core, tun, Revision(core),
        core == CoreKind.SingBox ? Path.GetDirectoryName(MihomoVersions.Active.Executable) : null);

    internal static string Fingerprint(string directory, CoreKind core, bool tun, string revision, string? driverDirectory = null)
    {
        var files = new List<string> { Executable(core) };
        if (core == CoreKind.Xray) files.AddRange(["geoip.dat", "geosite.dat"]);
        if (tun) files.Add("wintun.dll");
        var value = new StringBuilder(revision).Append('\n').Append(core).Append('\n');
        foreach (string file in files)
        {
            using var input = File.OpenRead(Path.Combine(file == "wintun.dll" ? driverDirectory ?? directory : directory, file));
            value.Append(file).Append(':').Append(Convert.ToHexString(SHA256.HashData(input))).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
    }

    internal static string LegacyRevision(string version, CoreKind core)
    {
        // Published hosts before beta.2 did not report a runtime stamp.
        if (version == "1.6-beta.1") return core switch
        {
            CoreKind.Mihomo => "mihomo-config-3", CoreKind.SingBox => "sing-box-config-2", _ => "xray-config-2"
        };
        if (core == CoreKind.Mihomo && version == "1.6.1") return "mihomo-config-2";
        return core switch { CoreKind.Mihomo => "mihomo-config-1", CoreKind.SingBox => "sing-box-config-1", _ => "xray-config-1" };
    }

    internal static RuntimeStamp? FindLegacy(CoreKind core, bool tun)
    {
        int session = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("Linkway.Session"))
        using (process)
        {
            try
            {
                if (process.SessionId == session && process.MainModule?.FileName is { } path &&
                    Path.GetDirectoryName(path) is { } directory && HostRuntime.IsSnapshot(directory))
                    return Read(directory, core, tun, legacy: true);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return null;
    }
}
