using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haul.Core;

/// <summary>The parts of yt-dlp's <c>--dump-json</c> output that Haul uses. Mirrors Media.swift.</summary>
public sealed class MediaInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("thumbnail")] public string? Thumbnail { get; set; }
    [JsonPropertyName("uploader")] public string? Uploader { get; set; }
    [JsonPropertyName("webpage_url")] public string? WebpageUrl { get; set; }
    [JsonPropertyName("extractor_key")] public string? ExtractorKey { get; set; }
    [JsonPropertyName("formats")] public List<MediaFormat>? Formats { get; set; }
    // Single-format results (some sites) put the format fields at the top level.
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("ext")] public string? Ext { get; set; }
    [JsonPropertyName("http_headers")] public Dictionary<string, string>? HttpHeaders { get; set; }

    /// <summary>yt-dlp's whole answer, to hand back to it (see MediaDownload). Holds signed links: never save or log it.</summary>
    [JsonIgnore] internal string? Raw { get; set; }

    [JsonIgnore]
    public IReadOnlyList<MediaFormat> AllFormats =>
        Formats is { Count: > 0 } ? Formats
        : Url is null ? []
        : [new MediaFormat { FormatId = "0", Ext = Ext ?? "mp4", Url = Url, HttpHeaders = HttpHeaders }];

    [JsonIgnore] public string DisplayTitle => string.IsNullOrEmpty(Title) ? Id : Title;

    public static MediaInfo Parse(string json) =>
        JsonSerializer.Deserialize(json, MediaJson.Default.MediaInfo) ?? throw new JsonException("empty");
}

public sealed class MediaFormat
{
    [JsonPropertyName("format_id")] public string FormatId { get; set; } = "";
    [JsonPropertyName("ext")] public string Ext { get; set; } = "";
    [JsonPropertyName("vcodec")] public string? VCodec { get; set; }
    [JsonPropertyName("acodec")] public string? ACodec { get; set; }
    [JsonPropertyName("width")] public double? Width { get; set; }
    [JsonPropertyName("height")] public double? Height { get; set; }
    [JsonPropertyName("fps")] public double? Fps { get; set; }
    [JsonPropertyName("tbr")] public double? Tbr { get; set; }
    [JsonPropertyName("abr")] public double? Abr { get; set; }
    [JsonPropertyName("audio_channels")] public double? AudioChannels { get; set; }
    // Sizes are numbers that some extractors write with a fraction, so read them as double.
    [JsonPropertyName("filesize")] public double? FileSize { get; set; }
    [JsonPropertyName("filesize_approx")] public double? FileSizeApprox { get; set; }
    [JsonPropertyName("protocol")] public string? Protocol { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("http_headers")] public Dictionary<string, string>? HttpHeaders { get; set; }
    [JsonPropertyName("format_note")] public string? FormatNote { get; set; }
    [JsonPropertyName("dynamic_range")] public string? DynamicRange { get; set; }
    [JsonPropertyName("has_drm")] public JsonElement? HasDrmRaw { get; set; } // true/false, or "maybe"
    [JsonPropertyName("language")] public string? Language { get; set; }
    [JsonPropertyName("downloader_options")] public DownloaderOptionsInfo? DownloaderOptions { get; set; }

    public sealed class DownloaderOptionsInfo
    {
        [JsonPropertyName("http_chunk_size")] public double? HttpChunkSize { get; set; }
    }

    [JsonIgnore] public int? HeightPixels => Height is { } h ? (int)h : null;
    [JsonIgnore] public bool HasDrm => HasDrmRaw is { ValueKind: JsonValueKind.True } || HasDrmRaw is { ValueKind: JsonValueKind.String };
    [JsonIgnore] public bool HasVideo => !string.IsNullOrEmpty(VCodec) && VCodec != "none";
    /// <summary>yt-dlp leaves acodec null when it does not know; treat "none" as definitely no audio.</summary>
    [JsonIgnore] public bool HasAudio => ACodec != "none" && (ACodec is not null || !HasVideo);
    [JsonIgnore] public bool IsVideoOnly => HasVideo && ACodec == "none";
    [JsonIgnore] public bool IsAudioOnly => VCodec == "none" && ACodec is not null && ACodec != "none";
    [JsonIgnore] public long? Size => (FileSize ?? FileSizeApprox) is { } s ? (long)s : null;
    /// <summary>Plain HTTP(S) files Haul's own engine can fetch with ranges. Streams (HLS, DASH fragments) go to yt-dlp.</summary>
    [JsonIgnore] public bool IsDirectHttp => (Protocol ?? "https") is "https" or "http" && Url is not null;
    [JsonIgnore] public bool IsDrc => FormatId.EndsWith("-drc", StringComparison.Ordinal) || (FormatNote ?? "").Contains("DRC");
    [JsonIgnore] public bool IsHdr => (DynamicRange ?? "").StartsWith("HDR", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public long? ChunkSize => DownloaderOptions?.HttpChunkSize is { } c and > 0 ? (long)c : null;

    [JsonIgnore]
    public string CodecFamily
    {
        get
        {
            string v = (VCodec ?? "").ToLowerInvariant();
            if (v.StartsWith("avc") || v.StartsWith("h264")) return "H.264";
            if (v.StartsWith("av01")) return "AV1";
            if (v.StartsWith("vp9") || v.StartsWith("vp09")) return "VP9";
            if (v.StartsWith("hev") || v.StartsWith("hvc") || v.StartsWith("h265")) return "HEVC";
            return v.Length == 0 ? "?" : v;
        }
    }
}

[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(MediaInfo))]
internal sealed partial class MediaJson : JsonSerializerContext;

public enum QualityKind { Video, AudioM4A, AudioMP3 }

/// <summary>One entry in the quality menu, e.g. "1080p60 · H.264 · 270 MB".</summary>
public sealed record QualityOption
{
    public required string Id { get; init; }
    public required QualityKind Kind { get; init; }
    public required string Label { get; init; }
    public required string Detail { get; init; }
    public int? Height { get; init; }
    public MediaFormat? Video { get; init; }
    public MediaFormat? Audio { get; init; }
    public long? EstimatedSize { get; init; }
    /// <summary>True when Windows' own Media Player plays the file without extra software.</summary>
    public bool PlaysInBuiltInPlayer { get; init; }
    public required string FileExtension { get; init; }
}

public static class QualityPicker
{
    /// <summary>
    /// Whether this PC decodes AV1 in hardware through Windows' media framework (what Media Player uses).
    /// Detected once; tests set it explicitly.
    /// </summary>
    public static bool PlaysAV1 { get; set; } = MediaSupport.HasHardwareAV1Decoder();

    public static List<QualityOption> Options(MediaInfo info)
    {
        var formats = info.AllFormats.Where(f => !f.HasDrm).ToList();
        var audio = BestAudio(formats);
        var result = new List<QualityOption>();

        // Group video by resolution and frame rate; keep the best codec for a PC in each group.
        var videos = formats.Where(f => f.HasVideo && f.HeightPixels is not null);
        foreach (var group in videos.GroupBy(f => $"{f.HeightPixels}p{((f.Fps ?? 30) > 32 ? "60" : "")}"))
        {
            var pick = group.MaxBy(Score)!;
            bool needsAudio = pick.IsVideoOnly;
            if (needsAudio && audio is null) continue;
            var pairedAudio = needsAudio ? audio : null;
            long size = (pick.Size ?? 0) + (pairedAudio?.Size ?? 0);
            bool playable = pick.CodecFamily == "H.264" || (pick.CodecFamily == "AV1" && PlaysAV1);
            int height = pick.HeightPixels!.Value;
            string label = height >= 2160 ? $"4K · {group.Key}" : height >= 1440 ? $"2K · {group.Key}" : group.Key;
            if (pick.IsHdr) label += " HDR";
            result.Add(new QualityOption
            {
                Id = group.Key,
                Kind = QualityKind.Video,
                Label = label,
                Detail = string.Join(" · ", new[] { pick.CodecFamily, size > 0 ? Format.Bytes(size) : null, playable ? null : "best played in VLC" }.OfType<string>()),
                Height = height,
                Video = pick,
                Audio = pairedAudio,
                EstimatedSize = size > 0 ? size : null,
                PlaysInBuiltInPlayer = playable,
                FileExtension = "mp4",
            });
        }
        result.Sort((a, b) => (b.Height ?? 0) != (a.Height ?? 0) ? (b.Height ?? 0).CompareTo(a.Height ?? 0) : string.CompareOrdinal(b.Id, a.Id));

        if (audio is not null)
        {
            bool isAac = (audio.ACodec ?? "").StartsWith("mp4a", StringComparison.Ordinal);
            result.Add(new QualityOption
            {
                Id = "audio-m4a",
                Kind = QualityKind.AudioM4A,
                Label = isAac ? "Audio only · M4A" : $"Audio only · {audio.Ext.ToUpperInvariant()}",
                Detail = string.Join(" · ", new[] { audio.Abr is { } abr ? $"{(int)abr} kbps" : null, audio.Size is { } s ? Format.Bytes(s) : null }.OfType<string>()),
                Audio = audio,
                EstimatedSize = audio.Size,
                PlaysInBuiltInPlayer = true,
                FileExtension = isAac ? "m4a" : audio.Ext,
            });
            result.Add(new QualityOption
            {
                Id = "audio-mp3",
                Kind = QualityKind.AudioMP3,
                Label = "Audio only · MP3",
                Detail = "converted, about 245 kbps",
                Audio = audio,
                PlaysInBuiltInPlayer = true,
                FileExtension = "mp3",
            });
        }
        return result;
    }

    /// <summary>The option to preselect: the highest quality the built-in player plays, up to <paramref name="maxHeight"/>.</summary>
    public static QualityOption? DefaultOption(IReadOnlyList<QualityOption> options, int maxHeight = 1080)
    {
        var videos = options.Where(o => o.Kind == QualityKind.Video).ToList();
        return videos.FirstOrDefault(o => (o.Height ?? 0) <= maxHeight && o.PlaysInBuiltInPlayer)
            ?? videos.FirstOrDefault(o => (o.Height ?? 0) <= maxHeight)
            ?? videos.FirstOrDefault()
            ?? options.FirstOrDefault();
    }

    /// <summary>Finds the option matching what the user typed: "1080", "1080p", "1080p60", "4k", "best", "audio", "mp3".</summary>
    public static QualityOption? Match(string text, IReadOnlyList<QualityOption> options)
    {
        string t = text.ToLowerInvariant();
        switch (t)
        {
            case "best": return options.FirstOrDefault(o => o.Kind == QualityKind.Video);
            case "audio" or "m4a": return options.FirstOrDefault(o => o.Kind == QualityKind.AudioM4A);
            case "mp3": return options.FirstOrDefault(o => o.Kind == QualityKind.AudioMP3);
        }
        if (options.FirstOrDefault(o => o.Id == t) is { } exact) return exact;
        string digits = new(t.TakeWhile(char.IsDigit).ToArray());
        int? wanted = t switch { "4k" => 2160, "2k" => 1440, "8k" => 4320, _ => int.TryParse(digits, out int n) ? n : null };
        if (wanted is null) return null;
        return options.FirstOrDefault(o => o.Kind == QualityKind.Video && o.Height == wanted)
            ?? options.FirstOrDefault(o => o.Kind == QualityKind.Video && (o.Height ?? 0) <= wanted);
    }

    static double Score(MediaFormat f)
    {
        int height = f.HeightPixels ?? 0;
        // H.264 up to 1080p plays everywhere. Above that YouTube has only AV1/VP9: AV1 when this PC
        // decodes it in hardware (smooth 4K), otherwise VP9, which is lighter to decode in software.
        double codec = f.CodecFamily switch
        {
            "H.264" => height <= 1080 ? 4 : 1,
            "AV1" => PlaysAV1 ? (height <= 1080 ? 3 : 5) : 0.5,
            "VP9" => height <= 1080 ? 2 : (PlaysAV1 ? 4 : 5),
            "HEVC" => 1.5, // Windows needs a paid extension to play HEVC
            _ => 0,
        };
        // Direct files beat streamed ones (Haul's engine can split them); bitrate breaks ties.
        double direct = f.IsDirectHttp ? 100 : 0;
        double hdrPenalty = f.IsHdr ? -0.5 : 0;
        return direct + codec * 10 + hdrPenalty + (f.Tbr ?? 0) / 1e6;
    }

    internal static MediaFormat? BestAudio(IEnumerable<MediaFormat> formats) =>
        formats.Where(f => f.IsAudioOnly && !f.IsDrc).MaxBy(AudioScore);

    static double AudioScore(MediaFormat f)
    {
        string a = f.ACodec ?? "";
        double aac = a.StartsWith("mp4a.40.2", StringComparison.Ordinal) ? 1000 : a.StartsWith("mp4a", StringComparison.Ordinal) ? 500 : 0;
        double stereo = (f.AudioChannels ?? 2) <= 2 ? 2000 : 0; // surround tracks often confuse players
        double original = (f.FormatNote ?? "").Contains("original", StringComparison.OrdinalIgnoreCase) ? 50 : 0;
        double direct = f.IsDirectHttp ? 5000 : 0;
        return direct + stereo + aac + original + (f.Abr ?? f.Tbr ?? 0);
    }
}
