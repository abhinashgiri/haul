namespace Haul.Core.App;

/// <summary>Running the user's own antivirus on a finished file (IDM: "Virus checker" program and parameters).</summary>
public static class Antivirus
{
    const string Token = "[File]";

    /// <summary>
    /// Only real programs (.exe, .com) may be the checker. Batch files and scripts (.bat, .cmd, .ps1, .vbs…) run through
    /// an interpreter (cmd.exe /c for .bat/.cmd) that re-reads the command line, so a file name chosen by a server
    /// (like "a&amp;calc&amp;.zip") could run other commands. Wrap such a script in a real program instead.
    /// </summary>
    public static bool IsAllowedProgram(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && Path.GetExtension(path.Trim().Trim('"')).ToLowerInvariant() is ".exe" or ".com";

    public const string NotAllowedMessage =
        "The antivirus program must be a program file (.exe or .com). Batch files and scripts (.bat, .cmd, .ps1…) aren't allowed: " +
        "a downloaded file's name could make them run other commands.";

    /// <summary>
    /// The arguments to start the checker with, one entry per argument (for ProcessStartInfo.ArgumentList, so no
    /// command-line parsing ever sees the path): the template split like Windows does (spaces, "quoted parts"),
    /// "[File]" (any case) replaced by the path; without "[File]" the path is added at the end.
    /// </summary>
    public static List<string> ArgumentList(string? template, string path)
    {
        template = string.IsNullOrWhiteSpace(template) ? Token : template.Trim();
        var args = Split(template);
        bool used = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].IndexOf(Token, StringComparison.OrdinalIgnoreCase) < 0) continue;
            args[i] = args[i].Replace(Token, path, StringComparison.OrdinalIgnoreCase);
            used = true;
        }
        if (!used) args.Add(path);
        return args;
    }

    /// <summary>
    /// The same as one command-line string (for showing; Haul starts the checker with <see cref="ArgumentList"/>).
    /// Arguments holding the path are always quoted.
    /// </summary>
    public static string Arguments(string? template, string path) =>
        string.Join(" ", ArgumentList(template, path).Select(a => a.Contains(path, StringComparison.Ordinal) ? Quote(a) : QuoteIfNeeded(a)));

    /// <summary>Splits arguments the way programs read them: spaces separate, "…" groups (the quotes are dropped), \" is a quote.</summary>
    public static List<string> Split(string text)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false, any = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"') { current.Append('"'); i++; any = true; continue; }
            if (c == '"') { inQuotes = !inQuotes; any = true; continue; }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (any) { result.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (any) result.Add(current.ToString());
        return result;
    }

    static string QuoteIfNeeded(string arg) => arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0 ? arg : Quote(arg);

    /// <summary>One argument, always in quotes (CommandLineToArgvW rules: backslashes before a quote or the end are doubled).</summary>
    public static string Quote(string arg)
    {
        var sb = new System.Text.StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            sb.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        sb.Append('\\', slashes * 2).Append('"');
        return sb.ToString();
    }
}
