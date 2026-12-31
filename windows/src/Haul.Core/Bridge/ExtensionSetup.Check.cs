using System.Text.Json;

namespace Haul.Core;

/// <summary>Whether the extension folder is ready for "Load unpacked"; if not, why, in words for the user.</summary>
/// <param name="Problem">Null when everything is there.</param>
public sealed record ExtensionFolderState(string? Problem)
{
    public bool Ready => Problem is null;
}

/// <summary>Checking (and repairing) the folder the user is about to pick, before sending them to the browser.</summary>
public static partial class ExtensionSetup
{
    /// <summary>Checks <see cref="Folder"/> and repairs it from <see cref="BundledFolder"/>. May take a second: not for the UI thread.</summary>
    public static ExtensionFolderState Prepare() => Prepare(BundledFolder, Folder);

    /// <summary>
    /// Checks <paramref name="target"/> (see <see cref="Check"/>); if something is wrong, copies the files again and
    /// checks once more, a few times (a browser or virus scanner may hold a file for a moment).
    /// </summary>
    public static ExtensionFolderState Prepare(string source, string target, int attempts = 3, TimeSpan? pause = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (BundledProblem(source) is { } bundled) return new ExtensionFolderState(bundled);
            var state = Check(source, target);
            if (state.Ready) return state;

            var reasons = new List<string>();
            try { Sync(source, target, (file, e) => reasons.Add($"{file}: {Reason(e)}")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { reasons.Add(Reason(e)); }

            state = Check(source, target);
            if (state.Ready) return state;
            if (attempt >= attempts)
                return reasons.Count == 0 ? state
                    : new ExtensionFolderState($"Haul couldn't copy the extension to {target}.\n{Shorten(reasons)}");
            Thread.Sleep(pause ?? TimeSpan.FromMilliseconds(300));
        }
    }

    /// <summary>
    /// Is <paramref name="target"/> a complete copy of the extension in <paramref name="source"/>? Every bundled file
    /// must be there with the same content (extra files don't matter), and the manifest and everything it names must
    /// exist. Changes nothing.
    /// </summary>
    public static ExtensionFolderState Check(string source, string target)
    {
        if (BundledProblem(source) is { } bundled) return new ExtensionFolderState(bundled);
        if (!Directory.Exists(target)) return new ExtensionFolderState($"The extension folder {target} doesn't exist.");
        var wrong = new List<string>();
        foreach (string file in ExtensionFiles(source))
        {
            try
            {
                string copy = Path.Combine(target, file);
                if (!File.Exists(copy)) wrong.Add($"{file}: missing");
                else if (!SameContent(Path.Combine(source, file), copy)) wrong.Add($"{file}: not the same as Haul's copy");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { wrong.Add($"{file}: {Reason(e)}"); }
        }
        // The same files as the (checked) bundled copy, so the manifest and what it names are fine too.
        return new ExtensionFolderState(wrong.Count == 0 ? null : $"The extension folder {target} isn't complete.\n{Shorten(wrong)}");
    }

    /// <summary>What's wrong with the copy installed with Haul, or null. Only a new installation can repair that one.</summary>
    static string? BundledProblem(string source)
    {
        const string cure = "Install Haul again (your downloads and settings stay), then try again.";
        try
        {
            string manifest = Path.Combine(source, "manifest.json");
            if (!File.Exists(manifest)) return $"The browser extension is missing from Haul's own folder ({source}). {cure}";
            var missing = ManifestFiles(ReadShared(manifest)).Where(f => !File.Exists(Path.Combine(source, f))).ToList();
            return missing.Count == 0 ? null : $"Haul's own copy of the browser extension is damaged ({source}). {cure}\nMissing: {Shorten(missing, ", ")}";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return $"Haul's own copy of the browser extension is damaged ({source}): manifest.json can't be read. {cure}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Haul can't read its own copy of the browser extension ({source}): {Reason(e)}";
        }
    }

    /// <summary>Every file a manifest names: icons, background, popup, options, content scripts. Throws if it isn't a manifest.</summary>
    internal static IReadOnlyList<string> ManifestFiles(ReadOnlyMemory<byte> json)
    {
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("manifest_version", out _)) throw new JsonException("not an extension manifest");
        var files = new List<string>();

        void Add(JsonElement value)   // a file name, a list of them, or an object with file names as values (icons by size)
        {
            if (value.ValueKind == JsonValueKind.String) files.Add(value.GetString()!.TrimStart('/'));
            else if (value.ValueKind == JsonValueKind.Array) foreach (var v in value.EnumerateArray()) Add(v);
            else if (value.ValueKind == JsonValueKind.Object) foreach (var p in value.EnumerateObject()) Add(p.Value);
        }
        void AddFrom(JsonElement parent, params string[] names)
        {
            if (parent.ValueKind != JsonValueKind.Object) return;
            foreach (string name in names) if (parent.TryGetProperty(name, out var value)) Add(value);
        }
        AddFrom(root, "icons", "options_page");
        if (root.TryGetProperty("background", out var background)) AddFrom(background, "service_worker", "scripts", "page");
        if (root.TryGetProperty("action", out var action)) AddFrom(action, "default_popup", "default_icon");
        if (root.TryGetProperty("options_ui", out var options)) AddFrom(options, "page");
        if (root.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
            foreach (var script in scripts.EnumerateArray()) AddFrom(script, "js", "css");
        return files.Where(f => f.Length > 0).Distinct().ToList();
    }

    static string Reason(Exception e) => e switch
    {
        UnauthorizedAccessException => "Windows didn't allow it (it may be in use or protected, or blocked by antivirus software)",
        IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => "it's in use by another program",
        _ => e.Message,
    };

    static string Shorten(List<string> items, string separator = "\n") =>
        string.Join(separator, items.Take(4)) + (items.Count > 4 ? $"{separator}and {items.Count - 4} more" : "");

    /// <summary>
    /// Copies to the clipboard, which another program often holds for a moment: tries a few times. True once
    /// <paramref name="arrived"/> confirms it. Continues on the caller's thread (the clipboard needs the UI thread).
    /// </summary>
    public static async Task<bool> CopyWithRetryAsync(Action copy, Func<bool> arrived, int attempts = 4, TimeSpan? pause = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { copy(); } catch (Exception) { /* busy; it may have been copied all the same */ }
            try { if (arrived()) return true; } catch (Exception) { /* busy */ }
            if (attempt >= attempts) return false;
            await Task.Delay(pause ?? TimeSpan.FromMilliseconds(200));
        }
    }
}

/// <summary>
/// The words of the setup window, kept here in one place: windows/GUIDE.md and windows/TESTING-BY-HAND.md must say the same
/// (a unit test compares them), and windows/tests/extension_setup_e2e.py does literally what they say in a real browser.
/// </summary>
public static class ExtensionSetupText
{
    public const string Step1 = "Click your browser. Haul copies the location of the extension folder and opens the browser.";
    public const string Step2 = "Go to the browser's extensions page: click the address bar, type chrome://extensions and press Enter (in Edge: edge://extensions). Skip this if the page is already open.";
    public const string Step3 = "Turn on “Developer mode”. In Chrome the switch is at the top right; in Edge it's on the left, near the bottom (maximize the Edge window if you don't see it).";
    public const string Step4 = "Click “Load unpacked”. In the window that opens, click the “Folder:” box at the bottom, press Ctrl+A, then Ctrl+V, and click “Select Folder”.";
    public const string NoItems = "“No items match your search”? The location went into the Search box at the top right. Click Cancel, click “Load unpacked” again, and use the “Folder:” box at the bottom.";
    public const string ManifestMissing = "“Manifest file is missing or unreadable”? A different folder was picked. Click “Copy location” in Haul, then do step 4 again.";
}
