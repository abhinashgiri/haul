using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Haul.Core.Tests;

/// <summary>
/// Requests refused before they were read to the end. The client must be able to send everything it announced and then
/// still read the answer: a server that closes with unread data resets the connection, and Windows then drops the
/// answer (the browser reports a network error instead of 413).
/// </summary>
public sealed class BridgeEarlyAnswerTests : IDisposable
{
    const string Origin = "Origin: chrome-extension://abcdefghijklmnopabcdefghijklmnop\r\n";
    readonly BrowserBridge _bridge = new("1.2.3", _ => Task.CompletedTask, port: 0);

    public BridgeEarlyAnswerTests() => Assert.True(_bridge.Start());

    public void Dispose() => _bridge.Dispose();

    /// <summary>Sends the head, waits (the answer is written meanwhile), sends the body in pieces, and only then reads. Any reset fails the test.</summary>
    async Task<string> SendAllThenRead(string head, int bodyBytes)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, _bridge.Port, cts.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token);
        await Task.Delay(30, cts.Token);
        var piece = new byte[128 * 1024];
        for (int left = bodyBytes; left > 0; left -= piece.Length)
        {
            await stream.WriteAsync(piece.AsMemory(0, Math.Min(left, piece.Length)), cts.Token);
            await Task.Delay(1, cts.Token);
        }
        await Task.Delay(30, cts.Token);
        using var answer = new MemoryStream();
        await stream.CopyToAsync(answer, cts.Token);
        return Encoding.UTF8.GetString(answer.ToArray());
    }

    [Theory]
    [InlineData("/add", BrowserBridge.MaxBodyBytes + 1)]
    [InlineData("/links", BrowserBridge.MaxLinksBodyBytes + 1)]
    [InlineData("/links", BrowserBridge.MaxLinksBodyBytes * 2)]
    public async Task TooLargeIsAnsweredEvenToAClientThatSendsEverythingFirst(string path, int size)
    {
        for (int i = 0; i < 20; i++)
        {
            string answer = await SendAllThenRead($"POST {path} HTTP/1.1\r\n{Origin}Content-Length: {size}\r\n\r\n", size);
            Assert.StartsWith("HTTP/1.1 413 ", answer);
            Assert.EndsWith("""{"error":"request too large"}""", answer);
        }
    }

    [Theory]
    [InlineData("Transfer-Encoding: chunked\r\n", 411)]
    [InlineData("Content-Length: abc\r\n", 400)]
    [InlineData("no colon here\r\n", 400)]
    public async Task OtherEarlyRefusalsArriveToo(string header, int status)
    {
        for (int i = 0; i < 10; i++)
            Assert.StartsWith($"HTTP/1.1 {status} ", await SendAllThenRead($"POST /add HTTP/1.1\r\n{Origin}{header}\r\n", 500_000));
    }

    [Fact]
    public async Task TooLongHeadersAreAnsweredToo()
    {
        string head = $"POST /add HTTP/1.1\r\n{Origin}X-Big: {new string('a', BrowserBridge.MaxHeaderBytes + 10)}";
        for (int i = 0; i < 10; i++) Assert.StartsWith("HTTP/1.1 431 ", await SendAllThenRead(head, 300_000));
    }

    [Theory]
    [InlineData(1, 100)]            // drips: stopped by the time limit
    [InlineData(1024 * 1024, 0)]    // floods: stopped by the byte limit (or the time limit on a slow PC)
    public async Task AClientThatNeverStopsIsCutOff(int pieceBytes, int pauseMs)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, _bridge.Port, cts.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /add HTTP/1.1\r\n{Origin}Content-Length: 999999999999\r\n\r\n"), cts.Token);
        var piece = new byte[pieceBytes];
        var clock = Stopwatch.StartNew();
        long sent = 0;
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (true)
            {
                await stream.WriteAsync(piece, cts.Token);
                sent += piece.Length;
                if (pauseMs > 0) await Task.Delay(pauseMs, cts.Token);
            }
        });
        Assert.True(clock.Elapsed < BrowserBridge.DrainTimeout + TimeSpan.FromSeconds(10), $"held for {clock.Elapsed}");
        // What the socket buffers may hold on top of the limit is far less than this.
        Assert.True(sent < BrowserBridge.MaxDrainBytes + 32L * 1024 * 1024, $"read {sent} bytes");
    }
}
