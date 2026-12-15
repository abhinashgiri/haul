import Foundation

/// Safe file names for server-supplied names (port of the Windows `FileNames`; the names are also safe to copy to
/// Windows), and "file (1).zip" when a name is taken.
public enum FileNames {
    private static let reserved: Set<String> = [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
    ]

    /// Replaces characters Windows forbids (`<>:"/\|?*` and control characters) with "_", trims spaces and dots at
    /// both ends, avoids reserved device names (CON, NUL, COM1…; "con.txt" too) and keeps the name at most 240
    /// characters (UTF-16 units, like Windows) and 250 UTF-8 bytes (the Mac's limit is 255), keeping a short extension.
    /// Empty → "download".
    public static func sanitize(_ name: String) -> String {
        var scalars = String.UnicodeScalarView()
        for s in name.unicodeScalars {
            scalars.append(s.value < 32 || s.value == 127 || "<>:\"/\\|?*".unicodeScalars.contains(s) ? "_" : s)
        }
        var cleaned = trimDots(String(scalars))
        if cleaned.isEmpty { return "download" }

        let stem = (cleaned.firstIndex(of: ".").map { String(cleaned[..<$0]) } ?? cleaned)
        if reserved.contains(trimEnd(stem).uppercased()) { cleaned = "_" + cleaned }

        if cleaned.utf16.count > 240 || cleaned.utf8.count > 250 {
            var ext = pathExtension(cleaned)
            if ext.isEmpty || ext.utf16.count > 16 { ext = "" }
            var stemPart = Substring(cleaned.utf16.count > ext.utf16.count ? String(cleaned.dropLast(ext.count)) : cleaned)
            while stemPart.utf16.count + ext.utf16.count > 240 || stemPart.utf8.count + ext.utf8.count > 250 { stemPart = stemPart.dropLast() }
            while let last = stemPart.last, last == " " || last == "." { stemPart = stemPart.dropLast() }
            cleaned = String(stemPart) + ext
        }
        return cleaned
    }

    /// "file.zip" → "file (1).zip", "file (2).zip"… until no file or folder has the name. `exists` is for tests.
    public static func unique(_ path: String, exists: (String) -> Bool = { FileManager.default.fileExists(atPath: $0) }) -> String {
        guard exists(path) else { return path }
        let dir = (path as NSString).deletingLastPathComponent
        let file = (path as NSString).lastPathComponent
        let ext = pathExtension(file)
        let stem = String(file.dropLast(ext.count))
        var n = 1
        while true {
            let candidate = (dir as NSString).appendingPathComponent("\(stem) (\(n))\(ext)")
            if !exists(candidate) { return candidate }
            n += 1
        }
    }

    /// The same for a URL.
    public static func unique(_ url: URL) -> URL { URL(fileURLWithPath: unique(url.path(percentEncoded: false))) }

    /// .NET `Path.GetExtension` of a name: from the last ".", with the dot ("" when none or when the name ends in ".").
    /// ".hidden" → ".hidden".
    public static func pathExtension(_ name: String) -> String {
        let file = name.split(separator: "/", omittingEmptySubsequences: false).last.map(String.init) ?? name
        guard let dot = file.lastIndex(of: "."), file.index(after: dot) != file.endIndex else { return "" }
        return String(file[dot...])
    }

    private static func trimDots(_ s: String) -> String {
        let ws = CharacterSet.whitespacesAndNewlines
        var t = s.trimmingCharacters(in: ws)
        while t.hasPrefix(".") { t.removeFirst() }
        while t.hasSuffix(".") { t.removeLast() }
        return t.trimmingCharacters(in: ws)
    }

    private static func trimEnd(_ s: String) -> String {
        var t = Substring(s)
        while let l = t.unicodeScalars.last, CharacterSet.whitespacesAndNewlines.contains(l) { t = t.dropLast() }
        return String(t)
    }
}
