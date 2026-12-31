using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Haul.Core;

/// <summary>Why a helper program (yt-dlp, ffmpeg, ffprobe, qjs) can't be used.</summary>
public enum HelperCause
{
    /// <summary>The file isn't there: removed by an antivirus, or an incomplete installation.</summary>
    Missing,
    /// <summary>Smart App Control, App Control for Business, AppLocker or a software restriction policy.</summary>
    BlockedByPolicy,
    BlockedByAntivirus,
    AccessDenied,
    /// <summary>It didn't start, or couldn't load one of its own parts, for another reason.</summary>
    Broken,
}

/// <summary>
/// A helper that can't run, recognised from Windows' error code, its exit status or what it printed, with a message
/// for people: which file, what stops working and what still works. It never suggests switching protection off.
/// </summary>
/// <param name="Helper">"yt-dlp", "ffmpeg", "ffprobe" or "qjs".</param>
/// <param name="Part">The helper started, but loading this file of its own failed (yt-dlp's DLLs: in %TEMP%\_MEI… for the one-file yt-dlp.exe, in _internal next to it for the unpacked one).</param>
/// <param name="Code">Windows' error code (GetLastError) or NTSTATUS exit status, 0 if unknown.</param>
public sealed partial record HelperProblem(string Helper, HelperCause Cause, string? Part = null, long Code = 0, string? Detail = null)
{
    public string FileName => Helper + ".exe";

    public string Message => $"{Reason} {Loss} Normal file downloads still work.";

    /// <summary>One sentence: which file and why.</summary>
    public string Reason => Cause switch
    {
        HelperCause.Missing when Part is not null => $"{FileName} started, but a part it needs ({Part}) is missing. An antivirus may have removed it, or the installation is incomplete. Installing Haul again puts it back.",
        HelperCause.Missing => $"{FileName}, a helper program Haul needs, is missing. An antivirus may have removed it, or the installation is incomplete. Installing Haul again puts it back.",
        HelperCause.BlockedByPolicy when Part is not null => $"{FileName} started, but Windows blocked a part it needs while loading {Part}: {PolicyReason}.",
        HelperCause.BlockedByPolicy => $"Windows blocked {FileName}, a helper program Haul needs: {PolicyReason}.",
        HelperCause.BlockedByAntivirus when Part is not null => $"Your antivirus blocked or removed a part of {FileName} ({Part}), a helper program Haul needs.",
        HelperCause.BlockedByAntivirus => $"Your antivirus blocked or removed {FileName}, a helper program Haul needs.",
        HelperCause.AccessDenied when Part is not null => $"{FileName} started, but Windows refused access to a part it needs ({Part}). A security program may be the reason.",
        HelperCause.AccessDenied => $"Windows refused to start {FileName}, a helper program Haul needs (access denied). A security program or the file's permissions may be the reason.",
        _ when Part is not null => $"{FileName} started, but couldn't load a part it needs ({Part}). A security program may have blocked or removed it.",
        _ => $"{FileName}, a helper program Haul needs, didn't start{(Detail is { Length: > 0 } d ? $": {d.TrimEnd('.', ' ')}" : "")}.",
    };

    string PolicyReason => Code switch
    {
        4556 or 4557 or 4558 => "its app control rates the file as unsafe or unwanted",
        4559 => "its app control couldn't check the file online",
        _ => "its app control (such as Smart App Control, or a rule set by your organisation) doesn't allow it, often because it can't confirm who made the file",
    };

    /// <summary>What stops working without this helper.</summary>
    public string Loss => Helper switch
    {
        "yt-dlp" => "YouTube and other video pages can't be downloaded.",
        "ffmpeg" => "Haul can't join a video's picture and sound or make M4A and MP3 files, so videos can't be downloaded.",
        "ffprobe" => "Some M4A and MP3 downloads from video pages won't work.",
        "qjs" => "YouTube videos may fail or offer fewer qualities. Other video sites aren't affected.",
        _ => "Some video downloads won't work.",
    };

    public HaulException ToException() => new(HaulErrorKind.Tool, Message, inner: new HelperProblemException(this));

    /// <summary>The helper problem behind an error, if that is what it is.</summary>
    public static HelperProblem? In(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException)
            if (e is HelperProblemException h) return h.Problem;
        return null;
    }

    static string NameOf(string path)
    {
        string file = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4].ToLowerInvariant() : file;
    }

    // Recognising what happened

    /// <summary>Starting the program failed with this Windows error code (Win32Exception.NativeErrorCode).</summary>
    public static HelperProblem FromStartError(string path, int code, string? message = null) =>
        new(NameOf(path), CauseOf(code) ?? HelperCause.Broken, Code: code, Detail: message);

    /// <summary>Win32 error codes, from winerror.h.</summary>
    internal static HelperCause? CauseOf(long code) => code switch
    {
        2 or 3 => HelperCause.Missing,                     // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
        5 => HelperCause.AccessDenied,                     // ERROR_ACCESS_DENIED
        225 or 226 => HelperCause.BlockedByAntivirus,      // ERROR_VIRUS_INFECTED, ERROR_VIRUS_DELETED
        577 => HelperCause.BlockedByPolicy,                // ERROR_INVALID_IMAGE_HASH
        786 or 1260 => HelperCause.BlockedByPolicy,        // ERROR_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY, ..._BY_POLICY
        4551 => HelperCause.BlockedByPolicy,               // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION
        >= 4556 and <= 4559 => HelperCause.BlockedByPolicy,  // ..._REPUTATION_MALICIOUS, _PUA, _DANGEROUS_EXT, _OFFLINE
        >= 4580 and <= 4582 => HelperCause.BlockedByPolicy,  // ..._REPUTATION_UNFRIENDLY_FILE, _UNATTAINABLE, _EXPLICIT_DENY_FILE
        _ => null,
    };

    /// <summary>
    /// The program started but ended badly: did Windows or an antivirus stop it from loading its own parts?
    /// Null for an ordinary failure (no video on the page, network…).
    /// </summary>
    /// <param name="systemMessage">Windows' text for an error code in this PC's language (helpers print the text, not the code).</param>
    public static HelperProblem? FromRun(string path, ChildProcess.Result result, Func<int, string?>? systemMessage = null)
    {
        if (result.ExitCode == 0) return null;
        string helper = NameOf(path);
        uint status = unchecked((uint)result.ExitCode);
        // A DLL the program is linked to was refused before its own code ran: only the exit status (ntstatus.h) tells.
        HelperCause? byStatus = status switch
        {
            0xC0000428 => HelperCause.BlockedByPolicy,                 // STATUS_INVALID_IMAGE_HASH
            >= 0xC0E90000 and <= 0xC0E9FFFF => HelperCause.BlockedByPolicy,  // "system integrity" facility
            0xC0000906 or 0xC0000907 => HelperCause.BlockedByAntivirus, // STATUS_VIRUS_INFECTED, STATUS_VIRUS_DELETED
            0xC0000022 => HelperCause.AccessDenied,                    // STATUS_ACCESS_DENIED
            0xC0000135 or 0xC0000142 => HelperCause.Broken,            // STATUS_DLL_NOT_FOUND, STATUS_DLL_INIT_FAILED
            _ => null,
        };
        if (byStatus is { } cause) return new(helper, cause, Code: status, Detail: $"status 0x{status:X8}");

        // yt-dlp.exe is a PyInstaller program: its loader and Python print these in English, followed by Windows' own
        // text for the error in the PC's language.
        string text = result.Stderr;
        string? part = null;
        bool gone = false;
        if (PythonDll().Match(text) is { Success: true } dll)
        {
            part = NameOfFile(dll.Groups[1].Value);
            // Unpacked layout: the file stays, so look. (One-file: its temporary folder is already deleted.)
            gone = dll.Groups[1].Value.Contains("_internal", StringComparison.OrdinalIgnoreCase) && !File.Exists(dll.Groups[1].Value);
        }
        else if (ImportFailed().Match(text) is { Success: true } import && text.Contains("Traceback", StringComparison.Ordinal))
            part = import.Groups[1].Value.Split('.')[^1] + ".pyd";
        else if (ModuleMissing().Match(text) is { Success: true } module && text.Contains("Failed to execute script", StringComparison.Ordinal))
            (part, gone) = (module.Groups[1].Value, true);   // a file removed from _internal
        if (part is not null)
        {
            int code = CodeIn(text, systemMessage ?? SystemMessage);
            // "The specified module could not be found" (126 or 2) here means one of the parts, not the helper itself.
            var why = gone ? HelperCause.Missing : CauseOf(code) is { } c and not HelperCause.Missing ? c : HelperCause.Broken;
            return new(helper, why, part, code);
        }
        // The loader itself gave up (couldn't unpack…). "Failed to execute script" is only the end of a Python error.
        var loader = LoaderError().Matches(text).FirstOrDefault(m => !m.Value.Contains("Failed to execute script", StringComparison.Ordinal));
        if (loader is not null) return new(helper, HelperCause.Broken, Detail: loader.Groups[1].Value.Trim());
        // Python itself couldn't start (its base library is missing or damaged).
        return FatalPython().Match(text) is { Success: true } fatal ? new(helper, HelperCause.Broken, Detail: fatal.Groups[1].Value.Trim()) : null;
    }

    static string NameOfFile(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    static readonly int[] KnownCodes = [4551, 1260, 4556, 4557, 4558, 4559, 4580, 4581, 4582, 786, 577, 225, 226, 5];

    static int CodeIn(string text, Func<int, string?> systemMessage)
    {
        if (WinError().Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int number)) return number;
        foreach (int code in KnownCodes)
            if (systemMessage(code)?.Trim().TrimEnd('.', '。') is { Length: >= 6 } known && text.Contains(known, StringComparison.OrdinalIgnoreCase))
                return code;
        // English texts, for when the helper's language isn't Haul's.
        if (text.Contains("Application Control policy has blocked", StringComparison.OrdinalIgnoreCase)) return 4551;
        if (text.Contains("blocked by group policy", StringComparison.OrdinalIgnoreCase)) return 1260;
        if (text.Contains("contains a virus", StringComparison.OrdinalIgnoreCase)) return 225;
        if (text.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)) return 5;
        return 0;
    }

    static string? SystemMessage(int code) => OperatingSystem.IsWindows() ? Marshal.GetPInvokeErrorMessage(code) : null;

    [GeneratedRegex(@"Failed to load Python (?:DLL|shared library) '([^']+)'")]
    private static partial Regex PythonDll();
    [GeneratedRegex(@"DLL load failed while importing ([\w.]+)")]
    private static partial Regex ImportFailed();
    [GeneratedRegex(@"^ModuleNotFoundError: No module named '([\w.]+)'", RegexOptions.Multiline)]
    private static partial Regex ModuleMissing();
    [GeneratedRegex(@"^(Fatal Python error: [^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex FatalPython();
    [GeneratedRegex(@"\[PYI-\d+:ERROR\] ([^\r\n]+)")]
    private static partial Regex LoaderError();
    [GeneratedRegex(@"\[WinError (\d+)\]")]
    private static partial Regex WinError();
}

/// <summary>Carries a <see cref="HelperProblem"/> inside the <see cref="HaulException"/> people see.</summary>
public sealed class HelperProblemException(HelperProblem problem) : Exception(problem.Reason)
{
    public HelperProblem Problem { get; } = problem;
}
