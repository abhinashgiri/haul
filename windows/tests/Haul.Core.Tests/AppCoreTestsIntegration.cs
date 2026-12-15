using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>The store with the real engine against Tests/rangeserver.py.</summary>
public class AppCoreTestsIntegration : IDisposable
{
    readonly TestFiles _files = new();
    public void Dispose() => _files.Dispose();

    SettingsStore Settings(Action<AppSettings>? more = null)
    {
        var settings = new SettingsStore(Path.Combine(_files.Root, "settings.json"));
        settings.Update(s =>
        {
            s.DownloadFolder = _files.Out;
            s.MaxSimultaneous = 2;
            more?.Invoke(s);
        });
        return settings;
    }

    [Fact]
    public async Task StoreDownloadsSeveralFilesByteIdentical()
    {
        var sources = new[] { _files.Make("one.bin", 3_000_000, 1), _files.Make("two.bin", 1_234_567, 2), _files.Make("three.bin", 700_001, 3) };
        using var server = new RangeServer(_files.Served, "--per-conn", "8M");
        var settings = Settings();
        using var store = new DownloadStore(settings, new EngineRunner(), Path.Combine(_files.Root, "downloads.json"));
        int maxRunning = 0;
        store.ItemChanged += (_, _) => maxRunning = Math.Max(maxRunning, store.RunningCount);
        var items = sources.Select(p => store.Add(new AddRequest { Url = server.Url(Path.GetFileName(p)).AbsoluteUri })).ToList();
        store.Start();

        await Wait.UntilAsync(() => items.All(i => store.Get(i.Id)!.State is DownloadState.Done or DownloadState.Failed), "all finished", 60);
        foreach (var (item, source) in items.Zip(sources))
        {
            var done = store.Get(item.Id)!;
            Assert.True(done.State == DownloadState.Done, done.Error);
            Assert.Equal(Path.Combine(_files.Out, Path.GetFileName(source)), done.SavedPath);
            Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(done.SavedPath!));
            Assert.Equal(new FileInfo(source).Length, done.Size);
        }
        Assert.InRange(maxRunning, 1, 2);
        Assert.Empty(Directory.GetFiles(_files.Out, "*.haul*"));
        Assert.True(settings.Current.HostConnections.ContainsKey("127.0.0.1"));   // adaptive runs teach HostMemory
    }

    [Fact]
    public async Task RefreshAddressResumesFromTheNewLink()
    {
        string source = _files.Make("big.bin", 4_000_000, 9);
        File.Copy(source, Path.Combine(_files.Served, "mirror.bin"));
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");
        var settings = Settings(s => { s.AdaptiveConnections = false; s.Connections = 2; });
        using var store = new DownloadStore(settings, new EngineRunner(), Path.Combine(_files.Root, "downloads.json"));
        var item = store.Add(new AddRequest { Url = server.Url("big.bin").AbsoluteUri });
        store.Start();
        await Wait.UntilAsync(() => store.Get(item.Id)!.Received > 1_000_000, "first megabyte");

        // Every progress report from the new link must start from what had arrived, not from zero.
        long resumedFrom = long.MaxValue;
        int reports = 0;
        store.ItemChanged += (_, i) =>
        {
            if (i.Id != item.Id || !i.Url.EndsWith("mirror.bin") || i.State != DownloadState.Running) return;
            Interlocked.Increment(ref reports);
            resumedFrom = Math.Min(resumedFrom, i.Received);
        };
        store.RefreshAddress(item.Id, server.Url("mirror.bin").AbsoluteUri);
        await Wait.UntilAsync(() => store.Get(item.Id)!.State is DownloadState.Done or DownloadState.Failed, "finished", 60);
        var done = store.Get(item.Id)!;
        Assert.True(done.State == DownloadState.Done, done.Error);
        Assert.Equal("big.bin", Path.GetFileName(done.SavedPath));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(done.SavedPath!));
        Assert.True(reports > 1, "no progress from the new link");
        Assert.True(resumedFrom >= 1_000_000, $"restarted at {resumedFrom} bytes instead of keeping what had arrived");
    }
}
