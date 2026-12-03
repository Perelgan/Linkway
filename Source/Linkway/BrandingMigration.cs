using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Linkway;

// Storage, HWID, live routing group IDs and named locks keep their established
// identities. Changing them would detach settings and already running VPN hosts.
internal static class BrandingMigration
{
    internal static void EnsureLauncher(string root)
    {
        string source = Path.Combine(root, "Libraries", "Linkway.Launcher.exe");
        if (!File.Exists(source)) return; // Normal Linkway package.
        string target = Path.Combine(root, "Linkway.exe");
        foreach (string path in new[] { root, Path.Combine(root, "Libraries"), source })
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка переходного обновления Linkway содержит ссылку.");
        if (File.Exists(target))
        {
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linkway.exe не должен быть ссылкой.");
            using var old = File.OpenRead(target);
            using var updated = File.OpenRead(source);
            if (SHA256.HashData(old).AsSpan().SequenceEqual(SHA256.HashData(updated))) return;
        }
        string temporary = Path.Combine(root, ".linkway-launcher-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void Run()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        EnsureLauncher(root);
        string legacy = Path.Combine(root, "VPNDesktop.exe"), launcher = Path.Combine(root, "Linkway.exe");
        if (!File.Exists(launcher)) return;
        // Keep the legacy launcher as a forwarder for pinned and custom shortcuts,
        // scheduled tasks, and shortcuts owned by another Windows account.
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            foreach (string name in new[] { "Linkway", "VPNDesktop" })
                if (string.Equals(run?.GetValue(name) as string, $"\"{legacy}\"", StringComparison.OrdinalIgnoreCase))
                {
                    run!.SetValue("Linkway", $"\"{launcher}\"");
                    if (name != "Linkway") run.DeleteValue(name, false);
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
            foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs,
                Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.CommonPrograms })
            foreach (string name in new[] { "Linkway.lnk", "Linkway — восстановление сети.lnk" })
            {
                string path = Path.Combine(Environment.GetFolderPath(folder), name);
                if (!File.Exists(path)) continue;
                try
                {
                    dynamic shortcut = shell.CreateShortcut(path);
                    if (!string.Equals((string)shortcut.TargetPath, legacy, StringComparison.OrdinalIgnoreCase)) continue;
                    shortcut.TargetPath = launcher;
                    shortcut.IconLocation = launcher + ",0";
                    shortcut.Save();
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
            }
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
