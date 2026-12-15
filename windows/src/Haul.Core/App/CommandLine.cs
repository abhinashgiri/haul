namespace Haul.Core.App;

/// <summary>
/// What Haul.exe was started with, IDM style: <c>Haul.exe /d URL [/p folder] [/f name] [/a] [/n] [/q] [/h] [/s]</c>
/// (also with "-" instead of "/", any case). Plain links and haul:// links work as before; <c>--show</c> and
/// <c>--hidden</c> are Haul's own.
/// </summary>
public sealed record AppCommand
{
    /// <summary>/d: the link to download.</summary>
    public string? Url { get; init; }
    /// <summary>/p: the folder to save in.</summary>
    public string? Folder { get; init; }
    /// <summary>/f: the file name to save as.</summary>
    public string? FileName { get; init; }
    /// <summary>/a: add to the main queue without starting it.</summary>
    public bool AddToQueue { get; init; }
    /// <summary>/n: no questions: no Add dialog.</summary>
    public bool Silent { get; init; }
    /// <summary>/q: close Haul after this download finishes successfully.</summary>
    public bool QuitWhenDone { get; init; }
    /// <summary>/h: IDM hangs up the modem; nothing to do today (accepted and ignored).</summary>
    public bool HangUp { get; init; }
    /// <summary>/s: start the main queue.</summary>
    public bool StartMainQueue { get; init; }
    public bool Show { get; init; }
    public bool Hidden { get; init; }
    /// <summary>Other words: plain links or haul:// links, handled one by one.</summary>
    public IReadOnlyList<string> Links { get; init; } = [];
    /// <summary>Problems worth telling (e.g. "/p needs a folder").</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool IsEmpty => Url is null && Links.Count == 0 && !StartMainQueue && !Show;

    public const string HiddenArgument = "--hidden";

    public static AppCommand Parse(IEnumerable<string> args)
    {
        string? url = null, folder = null, file = null;
        bool add = false, silent = false, quit = false, hang = false, start = false, show = false, hidden = false;
        var links = new List<string>();
        var warnings = new List<string>();
        var list = args.Select(a => a?.Trim() ?? "").Select(Unquote).Where(a => a.Length > 0).ToList();
        for (int i = 0; i < list.Count; i++)
        {
            string arg = list[i];
            string? Value(string name)
            {
                if (i + 1 < list.Count && !IsSwitch(list[i + 1])) return list[++i];
                warnings.Add($"{name} needs a value.");
                return null;
            }
            switch (SwitchName(arg))
            {
                case "d": url = Value("/d") ?? url; break;
                case "p": folder = Value("/p") ?? folder; break;
                case "f": file = Value("/f") ?? file; break;
                case "a": add = true; break;
                case "n": silent = true; break;
                case "q": quit = true; break;
                case "h": hang = true; break;
                case "s": start = true; break;
                case "show": show = true; break;
                case "hidden": hidden = true; break;
                case null: links.Add(arg); break;
                default: warnings.Add($"Unknown option {arg}."); break;
            }
        }
        return new AppCommand
        {
            Url = url, Folder = folder, FileName = file, AddToQueue = add, Silent = silent, QuitWhenDone = quit,
            HangUp = hang, StartMainQueue = start, Show = show, Hidden = hidden, Links = links, Warnings = warnings,
        };
    }

    /// <summary>"/d", "-D" → "d"; "--show" → "show"; anything else (a link, a path like "/home/x") → null.</summary>
    static string? SwitchName(string arg)
    {
        if (arg is "--show" or "--hidden") return arg[2..];
        if (arg.Length == 2 && arg[0] is '/' or '-' && char.IsAsciiLetter(arg[1])) return char.ToLowerInvariant(arg[1]).ToString();
        return null;
    }

    static bool IsSwitch(string arg) => SwitchName(arg) is not null;

    static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1].Trim() : s;
}
