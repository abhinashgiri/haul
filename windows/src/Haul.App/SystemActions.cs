using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Windows.Threading;
using Haul.Core.App;

namespace Haul.App;

/// <summary>The Windows side of the download store: keep awake, when-done actions, antivirus check, Recycle Bin.</summary>
/// <param name="settings">The live settings (the antivirus program).</param>
/// <param name="confirmWhenDone">Shows the countdown for sleep / hibernate / shut down / close Haul (UI thread).</param>
/// <param name="fileRemovedByAntivirus">Windows' check removed the file.</param>
/// <param name="problem">A title and message to show (the user's antivirus reported a problem, a program didn't start).</param>
public sealed partial class SystemActions(Dispatcher ui, Func<AppSettings> settings, Action<WhenDoneRequest> confirmWhenDone,
    Action<string> fileRemovedByAntivirus, Action<string, string> problem) : ISystemActions
{
    // Haul's own id for Attachment Services (lets the antivirus and policies recognise the caller).
    static readonly Guid ClientGuid = new("6B1F2C8E-3D4A-4E51-9A7C-48A1D2F0C3B7");

    public void KeepAwake(bool on) =>
        // SetThreadExecutionState is per thread: always call it on the UI thread, which lives as long as Haul.
        ui.BeginInvoke(() => SetThreadExecutionState(on ? EsContinuous | EsSystemRequired : EsContinuous));

    public void PerformWhenDone(WhenDoneRequest request)
    {
        switch (request.Action)
        {
            case WhenDoneAction.Nothing: return;
            case WhenDoneAction.RunProgram:
                // Not a power action: no countdown, just run it (hidden from nothing: it's the user's own program).
                if (request.Program is not { Length: > 0 } program) return;
                try
                {
                    var info = new ProcessStartInfo(program) { UseShellExecute = true, Arguments = request.Arguments ?? "",
                        WorkingDirectory = Path.GetDirectoryName(program) ?? "" };
                    Process.Start(info)?.Dispose();
                }
                catch (Exception e)
                {
                    problem($"{request.QueueName}: couldn't run a program", $"\"{Path.GetFileName(program)}\" didn't start: {e.Message}");
                }
                return;
            default:
                ui.BeginInvoke(() => confirmWhenDone(request));
                return;
        }
    }

    /// <summary>Runs the action now (after the countdown).</summary>
    public static void Execute(WhenDoneAction action, Action exitHaul)
    {
        switch (action)
        {
            case WhenDoneAction.Sleep: EnableShutdownPrivilege(); SetSuspendState(false, false, false); break;
            case WhenDoneAction.Hibernate: EnableShutdownPrivilege(); SetSuspendState(true, false, false); break;
            case WhenDoneAction.Shutdown:
                try
                {
                    var info = new ProcessStartInfo("shutdown.exe") { UseShellExecute = false, CreateNoWindow = true };
                    foreach (var a in new[] { "/s", "/t", "15", "/d", "p:0:0" }) info.ArgumentList.Add(a);
                    Process.Start(info)?.Dispose();
                }
                catch (Exception) { }
                exitHaul();
                break;
            case WhenDoneAction.Exit: exitHaul(); break;
        }
    }

    public void ScanFile(string path, string sourceUrl, string? referrer)
    {
        if (settings().AntivirusProgram is { Length: > 0 } program)
        {
            RunAntivirus(program, settings().AntivirusArguments, path);
            return;
        }
        // Attachment Services is a COM object that wants a single-threaded apartment; give it its own thread.
        var thread = new Thread(() =>
        {
            try
            {
                var ae = (IAttachmentExecute)new AttachmentServices();
                try
                {
                    ae.SetClientGuid(ClientGuid);
                    ae.SetClientTitle("Haul");
                    ae.SetLocalPath(path);
                    if (!string.IsNullOrEmpty(sourceUrl)) ae.SetSource(sourceUrl);
                    if (!string.IsNullOrEmpty(referrer)) ae.SetReferrer(referrer);
                    // Save() runs the installed antivirus on the file and writes the Mark of the Web.
                    int hr = ae.Save();
                    if (!File.Exists(path) || hr == unchecked((int)0x800700E1)) // ERROR_VIRUS_INFECTED
                        fileRemovedByAntivirus(path);
                }
                finally { Marshal.ReleaseComObject(ae); }
            }
            catch (Exception) { /* no antivirus check available; the Mark of the Web is already on the file */ }
        }) { IsBackground = true, Name = "Haul antivirus check" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>
    /// The user's own antivirus (Settings › Downloads): runs hidden with "[File]" replaced by the path; a non-zero exit
    /// code means it found a problem (or failed), which is shown with its last words.
    /// </summary>
    void RunAntivirus(string program, string? arguments, string path)
    {
        Task.Run(async () =>
        {
            string name = Path.GetFileName(path);
            if (!Antivirus.IsAllowedProgram(program))
            {
                problem("Antivirus check didn't run", Antivirus.NotAllowedMessage + " (Settings › Notifications)");
                return;
            }
            try
            {
                var info = new ProcessStartInfo(program)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                // One entry per argument: the file name is never re-parsed by a shell.
                foreach (var a in Antivirus.ArgumentList(arguments, path)) info.ArgumentList.Add(a);
                using var process = Process.Start(info);
                if (process is null) return;
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (Exception) { } return; }
                if (process.ExitCode == 0) return;
                string said = LastLines((await output.ConfigureAwait(false)) + "\n" + (await errors.ConfigureAwait(false)));
                problem("Antivirus reported a problem",
                    $"{Path.GetFileName(program)} reported a problem with \"{name}\" (exit code {process.ExitCode})." + (said.Length > 0 ? "\n\n" + said : ""));
            }
            catch (Exception e)
            {
                problem("Antivirus check didn't run", $"Haul couldn't start {Path.GetFileName(program)} to check \"{name}\": {e.Message}");
            }
        });
    }

    static string LastLines(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string tail = string.Join("\n", lines.TakeLast(4));
        return tail.Length > 400 ? tail[^400..] : tail;
    }

    public bool RecycleFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return !File.Exists(path);
        }
        catch (Exception) { return false; }
    }

    // Win32

    const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState([MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical, [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    /// <summary>Sleep/hibernate need SeShutdownPrivilege switched on (every user has it, but it starts off).</summary>
    static void EnableShutdownPrivilege()
    {
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0020 | 0x0008, out IntPtr token)) return;
            try
            {
                if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out long luid)) return;
                var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(token); }
        }
        catch (Exception) { }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges state, int length, IntPtr previous, IntPtr returnLength);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [ComImport, Guid("4125dd96-e03a-4103-8f70-e0597d803b9c")]
    class AttachmentServices;

    [ComImport, Guid("73db1241-1e85-4581-8e4f-a81e1d0f8c57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAttachmentExecute
    {
        void SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetClientGuid(in Guid guid);
        void SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void SetSource([MarshalAs(UnmanagedType.LPWStr)] string source);
        void SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string referrer);
        [PreserveSig] int CheckPolicy();
        [PreserveSig] int Prompt(IntPtr hwnd, int prompt, out int action);
        [PreserveSig] int Save();
        [PreserveSig] int Execute(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? verb, out IntPtr process);
        [PreserveSig] int SaveWithUI(IntPtr hwnd);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void ClearClientState();
    }
}
