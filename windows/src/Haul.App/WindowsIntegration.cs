using Haul.Core;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>Per-user (HKCU, no admin) registrations and first-launch file copies.</summary>
public static class WindowsIntegration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string HiddenArgument = "--hidden";

    static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Haul.exe");

    /// <summary>Makes haul://add?url=… links open Haul. Re-written on every start, so it follows Haul if it moves.</summary>
    public static void RegisterProtocol()
    {
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\haul");
            root.SetValue("", "URL:Haul link");
            root.SetValue("URL Protocol", "");
            using (var icon = root.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{ExePath}\",0");
            using var command = root.CreateSubKey(@"shell\open\command");
            command.SetValue("", $"\"{ExePath}\" \"%1\"");
        }
        catch (Exception) { /* not fatal: haul:// links just won't open Haul */ }
    }

    /// <summary>Start with Windows (in the tray, without showing the window).</summary>
    public static void SetStartWithWindows(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            string want = $"\"{ExePath}\" {HiddenArgument}";
            if (on)
            {
                // Never (re)write an entry for a Haul.exe that is gone (being uninstalled), and don't rewrite an
                // unchanged one: settings are saved often (window size, columns), each save calls this.
                if (File.Exists(ExePath) && key.GetValue("Haul") as string != want) key.SetValue("Haul", want);
            }
            else if (key.GetValue("Haul") is not null) key.DeleteValue("Haul", throwOnMissingValue: false);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Copies the helpers shipped next to Haul.exe (tools\ffmpeg.exe, qjs.exe…; not yt-dlp, see YtdlpInstall) to %LOCALAPPDATA%\Haul\bin
    /// when missing or older there, so yt-dlp can update itself in a folder Haul may write to.
    /// </summary>
    public static int InstallBundledTools()
    {
        int copied = 0;
        try
        {
            string source = Tools.BundledDirectory, target = Tools.BinDirectory;
            if (!Directory.Exists(source) || !File.Exists(ExePath)) return 0;
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                string dest = Path.Combine(target, Path.GetFileName(file));
                var src = new FileInfo(file);
                var dst = new FileInfo(dest);
                if (dst.Exists && dst.LastWriteTimeUtc >= src.LastWriteTimeUtc) continue;
                if (!File.Exists(ExePath)) break; // Haul is being uninstalled: stop copying.
                try
                {
                    string temp = dest + ".new";
                    File.Copy(file, temp, overwrite: true);
                    File.Move(temp, dest, overwrite: true);
                    copied++;
                }
                catch (IOException) { /* in use (a download is running it); next start */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception) { }
        return copied;
    }
}
