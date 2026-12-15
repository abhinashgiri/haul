using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.Core.Tests;

/// <summary>Passwords in links ("ftp://bob:s3cret@host/f") stay out of the list, downloads.json, errors and exports.</summary>
public class AppCoreTestsCredentials
{
    [Fact]
    public void StripAndPutBack()
    {
        var clean = LinkCredentials.Strip(new Uri("ftp://bob:s%40c%3Aret@host:2121/dir/f.bin"), out var credential);
        Assert.Equal("ftp://bob@host:2121/dir/f.bin", clean.AbsoluteUri);
        Assert.Equal("bob", credential!.UserName);
        Assert.Equal("s@c:ret", credential.Password);
        var back = LinkCredentials.WithCredential(clean, credential);
        LinkCredentials.Strip(back, out var again);
        Assert.Equal("s@c:ret", again!.Password);
        Assert.Equal("bob", again.UserName);

        // No password: nothing to hide (a user name alone stays, so saved site logins still match it).
        Assert.Equal("ftp://bob@host/f", LinkCredentials.Strip(new Uri("ftp://bob@host/f"), out var none).AbsoluteUri);
        Assert.Null(none);
        Assert.Equal("https://x.test/a", LinkCredentials.Strip(new Uri("https://x.test/a"), out _).AbsoluteUri);
        Assert.Equal("ftp://host/f", LinkCredentials.Strip(new Uri("ftp://:pw@host/f"), out var anon).AbsoluteUri);
        Assert.Equal("pw", anon!.Password);
    }

    [Theory]
    [InlineData("failed ftp://bob:s3cret@host/f: 530", "failed ftp://bob:***@host/f: 530")]
    [InlineData("see https://u:p%40ss@x.test/a and ftps://a:b@y/z", "see https://u:***@x.test/a and ftps://a:***@y/z")]
    [InlineData("no links here", "no links here")]
    [InlineData("ftp://bob@host/f", "ftp://bob@host/f")]
    public void RedactsPasswordsInText(string text, string expected) => Assert.Equal(expected, LinkCredentials.Redact(text));

    [Fact]
    public void RedactsAKnownPasswordAnywhere() =>
        Assert.Equal("login *** refused", LinkCredentials.Redact("login s3cret refused", "s3cret"));

    [Fact]
    public void PasswordNeverReachesTheListButTheEngineGetsIt()
    {
        using var f = new AppFixture();
        var item = f.Add("ftp://bob:s3cret@ftp.example.com/pub/f.bin");
        Assert.Equal("ftp://bob@ftp.example.com/pub/f.bin", item.Url);   // what the list, Properties and "Copy link" show
        Assert.Equal("s3cret", f.Secrets.Read(LinkCredentials.SecretTarget(item.Id))?.Secret);

        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(item.Id), "running");
        Assert.Equal("s3cret", f.Runner.Active(item.Id).Job.Credential?.Password);   // only the engine gets it, in memory
        Assert.DoesNotContain("s3cret", f.Runner.Active(item.Id).Job.Item.Url);
        Assert.DoesNotContain("s3cret", f.Store.Get(item.Id)!.Url);

        f.Runner.Fail(item.Id, "couldn't reach ftp://bob:s3cret@ftp.example.com (s3cret)");
        Wait.Until(() => f.State(item.Id) == DownloadState.Failed, "failed");
        Assert.DoesNotContain("s3cret", f.Store.Get(item.Id)!.Error);

        f.Store.SaveNow();
        Assert.DoesNotContain("s3cret", File.ReadAllText(f.ListPath));
        Assert.DoesNotContain("s3cret", string.Join("\n", f.Store.Items.Select(i => i.Url + i.Error)));
        Assert.True(f.Store.FindDuplicates("ftp://bob:s3cret@ftp.example.com/pub/f.bin", f.Downloads, "f.bin").SameLink is not null);

        // A new password from "Refresh download address" replaces the saved one.
        f.Store.RefreshAddress(item.Id, "ftp://bob:n3w@mirror.example.com/pub/f.bin");
        Assert.Equal("ftp://bob@mirror.example.com/pub/f.bin", f.Store.Get(item.Id)!.Url);
        Assert.Equal("n3w", f.Secrets.Read(LinkCredentials.SecretTarget(item.Id))?.Secret);

        // Removing the download deletes its password.
        f.Store.Remove(item.Id);
        Wait.Until(() => f.Secrets.Read(LinkCredentials.SecretTarget(item.Id)) is null, "secret deleted");
    }

    [Fact]
    public void OldListsWithPasswordsAreCleanedOnLoad()
    {
        using var f = new AppFixture();
        var id = Guid.NewGuid();
        f.Store.Dispose();   // (it saves its own, empty list)
        File.WriteAllText(f.ListPath, $$"""
            { "version": 1, "items": [ { "id": "{{id}}", "url": "ftp://bob:s3cret@h.example/a.bin", "fileName": "a.bin", "folder": "{{f.Downloads.Replace("\\", "\\\\")}}", "state": "Paused" } ] }
            """);
        using var store = f.NewStore();
        Assert.Equal("ftp://bob@h.example/a.bin", store.Get(id)!.Url);
        Assert.Equal("s3cret", f.Secrets.Read(LinkCredentials.SecretTarget(id))?.Secret);
        Assert.DoesNotContain("s3cret", File.ReadAllText(f.ListPath));   // rewritten at once
        Assert.Contains("s3cret", store.LinkForRunning(store.Get(id)!));
    }

    [Fact]
    public void OldVideoTitlesAndNotesLoseThePasswordToo()
    {
        using var f = new AppFixture();
        var video = Guid.NewGuid();
        var file = Guid.NewGuid();
        f.Store.Dispose();
        string folder = f.Downloads.Replace("\\", "\\\\");
        File.WriteAllText(f.ListPath, $$"""
            { "version": 1, "items": [
              { "id": "{{video}}", "kind": "Video", "url": "https://bob:s3cret@videos.example/watch?v=1", "title": "https://bob:s3cret@videos.example/watch?v=1",
                "qualityId": "1080", "folder": "{{folder}}", "state": "Failed", "error": "GET https://bob:s3cret@videos.example/watch?v=1 failed",
                "description": "from https://bob:s3cret@videos.example/" },
              { "id": "{{file}}", "url": "https://h.example/a.zip", "fileName": "a.zip", "title": "see ftp://amy:hunter22@old.example/a.zip", "folder": "{{folder}}", "state": "Paused" }
            ] }
            """);
        using var store = f.NewStore();
        var v = store.Get(video)!;
        Assert.Equal("https://bob@videos.example/watch?v=1", v.Url);
        Assert.Equal(v.Url, v.Title);
        Assert.DoesNotContain("s3cret", v.DisplayName + v.Error + v.Description + v.Note);
        Assert.DoesNotContain("hunter22", store.Get(file)!.Title);
        string saved = File.ReadAllText(f.ListPath);
        Assert.DoesNotContain("s3cret", saved);
        Assert.DoesNotContain("hunter22", saved);
        var entries = LinkLists.FromItems(store.Items, f.Settings.Current);
        foreach (var format in new[] { LinkListFormat.Json, LinkListFormat.Text, LinkListFormat.Ef2 })
        {
            string text = LinkLists.Write(entries, format);
            Assert.DoesNotContain("s3cret", text);
            Assert.DoesNotContain("hunter22", text);
        }
        // Export also cleans entries that come from elsewhere (e.g. an imported list with such a title).
        var foreign = new LinkEntry { Url = "https://u:p4ssw0rd@x.example/v", Kind = "video", Title = "https://u:p4ssw0rd@x.example/v" };
        Assert.DoesNotContain("p4ssw0rd", LinkLists.ToJson([foreign]));
    }

    [Fact]
    public async Task RealFtpDownloadStillLogsIn()
    {
        using var files = new TestFiles();
        string source = files.Make("secret.bin", 1_500_000, seed: 5);
        using var server = new PyServer("ftpserver.py", [files.Served, "--user", "bob", "--password", "s3cret"]);
        var settings = new SettingsStore(Path.Combine(files.Root, "settings.json"));
        settings.Update(s => s.DownloadFolder = files.Out);
        var secrets = new InMemorySecretStore();
        string list = Path.Combine(files.Root, "downloads.json");
        using var store = new DownloadStore(settings, new EngineRunner(), list, secrets: secrets);
        var item = store.Add(new AddRequest { Url = $"ftp://bob:s3cret@127.0.0.1:{server.Port}/secret.bin" });
        store.Start();
        await Wait.UntilAsync(() => store.Get(item.Id)!.State is DownloadState.Done or DownloadState.Failed, "finished", 60);
        var done = store.Get(item.Id)!;
        Assert.True(done.State == DownloadState.Done, done.Error);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(done.SavedPath!));
        store.SaveNow();
        Assert.DoesNotContain("s3cret", File.ReadAllText(list));
        foreach (var state in Directory.GetFiles(files.Out, "*", SearchOption.AllDirectories).Where(p => !p.EndsWith(".bin")))
            Assert.DoesNotContain("s3cret", File.ReadAllText(state));
    }
}
