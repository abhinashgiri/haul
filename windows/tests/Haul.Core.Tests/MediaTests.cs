namespace Haul.Core.Tests;

public class QualityPickerTests
{
    static MediaInfo BigBuckBunny() =>
        MediaInfo.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "bigbuckbunny.json")));

    static List<QualityOption> Options(bool av1)
    {
        bool saved = QualityPicker.PlaysAV1;
        QualityPicker.PlaysAV1 = av1;
        try { return QualityPicker.Options(BigBuckBunny()); }
        finally { QualityPicker.PlaysAV1 = saved; }
    }

    [Fact]
    public void ListsEveryResolutionBestFirstThenAudio()
    {
        var ids = Options(av1: false).Select(o => o.Id).ToList();
        Assert.Equal(["2160p60", "1440p60", "1080p60", "720p60", "720p", "480p", "360p", "240p", "144p", "audio-m4a", "audio-mp3"], ids);
    }

    [Fact]
    public void UsesH264UpTo1080pWithStereoAacAudio()
    {
        var hd = Options(av1: false).Single(o => o.Id == "1080p60");
        Assert.Equal("299", hd.Video!.FormatId);       // H.264, a direct file (not the HLS copy 312)
        Assert.Equal("140", hd.Audio!.FormatId);       // AAC stereo, not the DRC, 5.1 or Opus tracks
        Assert.True(hd.PlaysInBuiltInPlayer);
        Assert.Equal("mp4", hd.FileExtension);
        Assert.StartsWith("H.264 · ", hd.Detail);
    }

    [Fact]
    public void Above1080pPicksAV1OnlyWhenThePcDecodesItInHardware()
    {
        var withoutAv1 = Options(av1: false).Single(o => o.Id == "2160p60");
        Assert.Equal("315", withoutAv1.Video!.FormatId); // VP9
        Assert.False(withoutAv1.PlaysInBuiltInPlayer);
        Assert.Contains("VLC", withoutAv1.Detail);
        Assert.StartsWith("4K · ", withoutAv1.Label);

        var withAv1 = Options(av1: true).Single(o => o.Id == "2160p60");
        Assert.Equal("401", withAv1.Video!.FormatId);    // AV1
        Assert.True(withAv1.PlaysInBuiltInPlayer);
    }

    [Fact]
    public void DefaultIsTheBestThatPlaysEverywhereUpTo1080p()
    {
        Assert.Equal("1080p60", QualityPicker.DefaultOption(Options(av1: false))!.Id);
        Assert.Equal("720p60", QualityPicker.DefaultOption(Options(av1: false), maxHeight: 720)!.Id);
    }

    [Theory]
    [InlineData("best", "2160p60")]
    [InlineData("4k", "2160p60")]
    [InlineData("2K", "1440p60")]
    [InlineData("1080", "1080p60")]
    [InlineData("720", "720p60")]
    [InlineData("720p", "720p")]
    [InlineData("1000", "720p60")]
    [InlineData("audio", "audio-m4a")]
    [InlineData("m4a", "audio-m4a")]
    [InlineData("mp3", "audio-mp3")]
    public void MatchesWhatPeopleType(string typed, string expected) =>
        Assert.Equal(expected, QualityPicker.Match(typed, Options(av1: false))!.Id);

    [Fact]
    public void UnknownQualityMatchesNothing() => Assert.Null(QualityPicker.Match("blue", Options(av1: false)));

    [Fact]
    public void AudioOptionsAreM4AAndMp3()
    {
        var options = Options(av1: false);
        var m4a = options.Single(o => o.Kind == QualityKind.AudioM4A);
        Assert.Equal("Audio only · M4A", m4a.Label);
        Assert.Equal("m4a", m4a.FileExtension);
        Assert.Equal("mp3", options.Single(o => o.Kind == QualityKind.AudioMP3).FileExtension);
    }

    [Fact]
    public void DrmFormatsAreNeverOffered()
    {
        var info = MediaInfo.Parse("""
            {"id":"x","formats":[
              {"format_id":"a","ext":"mp4","vcodec":"avc1","acodec":"mp4a.40.2","height":720,"url":"https://e.invalid/a","has_drm":true},
              {"format_id":"b","ext":"mp4","vcodec":"avc1","acodec":"mp4a.40.2","height":480,"url":"https://e.invalid/b","has_drm":"maybe"},
              {"format_id":"c","ext":"mp4","vcodec":"avc1","acodec":"mp4a.40.2","height":360,"url":"https://e.invalid/c","has_drm":false}]}
            """);
        Assert.Equal(["360p"], QualityPicker.Options(info).Select(o => o.Id));
    }

    [Fact]
    public void SingleFileResultsBecomeOneFormat()
    {
        var info = MediaInfo.Parse("""{"id":"clip","title":"A clip","url":"https://e.invalid/clip.mp4","ext":"mp4"}""");
        var format = Assert.Single(info.AllFormats);
        Assert.Equal("https://e.invalid/clip.mp4", format.Url);
        Assert.True(format.IsDirectHttp);
    }

    [Fact]
    public void ReadsNumbersWrittenWithFractionsOrAsText()
    {
        var info = MediaInfo.Parse("""{"id":"x","formats":[{"format_id":"1","ext":"mp4","vcodec":"avc1","acodec":"none","height":"720","filesize_approx":123456.7,"downloader_options":{"http_chunk_size":10485760}}]}""");
        var f = info.Formats![0];
        Assert.Equal(720, f.HeightPixels);
        Assert.Equal(123456, f.Size);
        Assert.Equal(10485760, f.ChunkSize);
    }
}

public class MediaDownloadTests
{
    [Fact]
    public void CleanErrorKeepsTheMessageForPeople()
    {
        string stderr = "WARNING: something\nERROR: [youtube] dQw4w9WgXcQ: Video unavailable. This video is private\n";
        Assert.Equal("Video unavailable. This video is private", MediaDownload.CleanError(stderr));
    }

    [Fact]
    public void FileNamesAreSafeForWindows()
    {
        var info = new MediaInfo { Id = "x", Title = "Live: \"Best\" of 2026 / Part 1?" };
        var option = new QualityOption { Id = "1080p60", Kind = QualityKind.Video, Label = "", Detail = "", FileExtension = "mp4" };
        Assert.Equal("Live_ _Best_ of 2026 _ Part 1_ [1080p60].mp4", new MediaDownload(info, option, ".").FinalName());
        var mp3 = option with { Id = "audio-mp3", Kind = QualityKind.AudioMP3, FileExtension = "mp3" };
        Assert.Equal("Live_ _Best_ of 2026 _ Part 1_.mp3", new MediaDownload(info, mp3, ".").FinalName());
    }

    [Fact]
    public void FindsHelpersInHaulToolsDir()
    {
        string dir = Directory.CreateTempSubdirectory("haul-tools-").FullName;
        string name = OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";
        File.WriteAllText(Path.Combine(dir, name), "");
        string? saved = Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR");
        Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", dir);
        try { Assert.Equal(Path.Combine(dir, name), Tools.Find("yt-dlp")); }
        finally { Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", saved); Directory.Delete(dir, true); }
    }

    [Fact]
    public void AV1DetectionNeverThrows() => _ = MediaSupport.HasHardwareAV1Decoder();
}
