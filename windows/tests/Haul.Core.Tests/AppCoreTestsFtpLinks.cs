using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>ftp:// and ftps:// links enter Haul everywhere http does, always as files; and video redownload.</summary>
public class AppCoreTestsFtpLinks
{
    [Theory]
    [InlineData("ftp://ftp.example.com/pub/file.iso", true)]
    [InlineData("  ftps://files.example.com/a/b/data.bin ", true)]
    [InlineData("ftp://user:secret@ftp.example.com/x.zip", true)]
    [InlineData("FTP://FTP.EXAMPLE.COM/X.ZIP", true)]
    [InlineData("file:///C:/x.zip", false)]
    [InlineData("gopher://example.com/x", false)]
    [InlineData("mailto:a@example.com", false)]
    [InlineData("ftp:///nohost.zip", false)]
    public void FtpLinksAreDownloadableLinks(string text, bool ok) =>
        Assert.Equal(ok, LinkDetection.AsWebLink(text) is not null);

    [Fact]
    public void ClipboardOffersFtpFilesButNotFolders()
    {
        Assert.NotNull(LinkDetection.DownloadableLink("ftp://ftp.example.com/pub/README"));   // any file over ftp
        Assert.NotNull(LinkDetection.DownloadableLink("ftps://ftp.example.com/pub/data.iso"));
        Assert.Null(LinkDetection.DownloadableLink("ftp://ftp.example.com/pub/"));   // a folder listing
        Assert.Null(LinkDetection.DownloadableLink("ftp://ftp.example.com/pub/a.iso", new SkipRules { SiteExceptions = ["example.com"] }));
    }

    [Fact]
    public void FtpLinksAreNeverVideoPages()
    {
        var url = new Uri("ftp://www.youtube.com/watch?v=x");
        Assert.False(VideoSites.IsVideoPage(url));
        Assert.False(VideoSites.IsPlaylist(new Uri("ftp://youtube.com/playlist?list=1")));
        Assert.True(VideoSites.IsVideoPage(new Uri("https://www.youtube.com/watch?v=x")));
        var pending = PendingAdd.From(url);
        Assert.False(pending.IsVideoPage);
    }

    [Fact]
    public void HaulLinksAndDropsCarryFtp()
    {
        var link = HaulUrl.Parse("haul://add?url=" + Uri.EscapeDataString("ftp://ftp.example.com/pub/a b.iso"));
        Assert.NotNull(link);
        Assert.StartsWith("ftp://ftp.example.com/pub/", link!.Url);

        using var f = new AppFixture();
        var actions = new AppActions(f.Store, f.Settings);
        var dropped = actions.LinkDropped("ftps://ftp.example.com/x.bin");
        Assert.Equal(IncomingAction.ShowAddDialog, dropped.Action);
        Assert.False(dropped.Pending!.IsVideoPage);
        Assert.Equal(IncomingAction.ShowAddDialog, actions.OpenHaulUrl(HaulUrl.Build("ftp://h.example/f.zip")).Action);
        Assert.Equal(IncomingAction.Ignored, actions.LinkDropped("gopher://x/y").Action);
    }

    [Fact]
    public async Task BrowserFtpDownloadStartsDirectlyAsAFile()
    {
        using var f = new AppFixture(s => s.AskBeforeBrowserDownloads = false);
        var info = new RemoteInfo
        {
            OriginalUrl = new Uri("ftp://ftp.example.com/pub/tool.zip"), FinalUrl = new Uri("ftp://ftp.example.com/pub/tool.zip"),
            Size = 5000, AcceptsRanges = true, SuggestedFilename = "tool.zip",
        };
        var actions = new AppActions(f.Store, f.Settings, (_, _, _) => Task.FromResult(info));
        var result = await actions.ReceivedFromBrowserAsync(new IncomingLink("ftp://ftp.example.com/pub/tool.zip"));
        Assert.Equal(IncomingAction.Started, result.Action);
        Assert.Equal(DownloadKind.File, result.Item!.Kind);
        Assert.Equal("tool.zip", result.Item.FileName);
    }

    [Fact]
    public void StoreAcceptsFtpAsFilesOnly()
    {
        using var f = new AppFixture();
        var a = f.Add("ftp://ftp.example.com/pub/big.iso", r => r.Kind = DownloadKind.Video);   // can't be a video page
        Assert.Equal(DownloadKind.File, a.Kind);
        Assert.Equal("big.iso", a.FileName);
        Assert.Equal("Compressed", a.Category);
        Assert.NotNull(a.ResumeKey);
        var b = f.Add("ftps://ftp.example.com/data/report.pdf");
        Assert.Equal("report.pdf", b.FileName);

        f.Store.RefreshAddress(a.Id, "ftps://mirror.example.com/pub/big.iso");
        Assert.Equal("ftps://mirror.example.com/pub/big.iso", f.Store.Get(a.Id)!.Url);
        Assert.Throws<ArgumentException>(() => f.Add("gopher://example.com/x"));
        Assert.Throws<ArgumentException>(() => f.Store.RefreshAddress(a.Id, "file:///C:/x"));

        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "ftp download runs through the normal runner");
        Assert.Equal(DownloadKind.File, f.Runner.Active(a.Id).Job.Item.Kind);
    }

    [Fact]
    public void VideoRedownloadReplacesTheOldFileUnderTheSameName()
    {
        using var f = new AppFixture();
        var v = f.Add("https://www.youtube.com/watch?v=abc", r => { r.Kind = DownloadKind.Video; r.QualityId = "1080p"; });
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(v.Id), "video running");
        string original = Path.Combine(f.Store.Get(v.Id)!.Folder, "Clip [1080p].mp4");
        f.Runner.FinishAt(v.Id, original, [1, 1]);
        Wait.Until(() => f.State(v.Id) == DownloadState.Done, "video done");
        Assert.Equal(original, f.Store.Get(v.Id)!.SavedPath);

        f.Store.Redownload(v.Id);
        Assert.Equal(ReplaceMode.Overwrite, f.Store.Get(v.Id)!.Replace);
        Wait.Until(() => f.Runner.ActiveIds.Contains(v.Id), "downloading again");
        Assert.Equal([1, 1], File.ReadAllBytes(original));   // old file still there while the new one downloads
        // The pipeline saves under a free name next to it…
        string fresh = Path.Combine(Path.GetDirectoryName(original)!, "Clip [1080p] (1).mp4");
        f.Runner.FinishAt(v.Id, fresh, [2, 2, 2]);
        Wait.Until(() => f.State(v.Id) == DownloadState.Done, "done again");
        // …which then replaces the old file under its name.
        var done = f.Store.Get(v.Id)!;
        Assert.Equal(original, done.SavedPath);
        Assert.Equal("Clip [1080p].mp4", done.FileName);
        Assert.Equal([2, 2, 2], File.ReadAllBytes(original));
        Assert.False(File.Exists(fresh));
        Assert.Null(done.Replace);
    }
}
