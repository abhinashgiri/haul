namespace Haul.Core.App;

/// <summary>Running the user's own antivirus on a finished file (IDM: "Virus checker" program and parameters).</summary>
public static class Antivirus
{
    /// <summary>
    /// The arguments with "[File]" replaced by the path, quoted for the Windows command line. "[File]" already in
    /// quotes keeps them; without "[File]" the path is added at the end.
    /// </summary>
    public static string Arguments(string? template, string path)
    {
        template = string.IsNullOrWhiteSpace(template) ? "[File]" : template.Trim();
        string quoted = Quote(path);
        const string token = "[File]";
        if (template.IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0) return template + " " + quoted;
        // "\"[File]\"": the quotes are already there; put the bare path between them.
        string result = template.Replace("\"" + token + "\"", "\u0001", StringComparison.OrdinalIgnoreCase);
        result = result.Replace(token, quoted, StringComparison.OrdinalIgnoreCase);
        return result.Replace("\u0001", quoted);
    }

    /// <summary>A path as one command-line argument (CommandLineToArgvW rules: quotes, and backslashes before them).</summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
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
