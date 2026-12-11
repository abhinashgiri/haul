using System.Net;
using System.Net.Sockets;

namespace Haul.Core;

/// <summary>
/// Connects the way browsers, curl and macOS do ("Happy Eyeballs", RFC 8305): when a server name has
/// several addresses, start with the first, and if it hasn't connected within 250 ms (or failed),
/// also try the next one, alternating IPv6 and IPv4. The first to connect wins.
///
/// .NET on its own tries the addresses one after another and waits for the full connect timeout on an
/// address that never answers. Found on a real network: one of GitHub's four download addresses
/// silently dropped packets, so .NET timed out after 30 s where curl took 0.1 s.
/// </summary>
internal static class HappyEyeballs
{
    internal static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>For <see cref="SocketsHttpHandler.ConnectCallback"/>. The token already carries the connect timeout.</summary>
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(endPoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken).ConfigureAwait(false);
        var socket = await ConnectAsync(addresses, endPoint.Port, cancellationToken).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    internal static async Task<Socket> ConnectAsync(IPAddress[] addresses, int port, CancellationToken cancellationToken)
    {
        var ordered = Interleave(addresses);
        if (ordered.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        using var attempts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<Socket>>();
        Exception? lastError = null;
        int next = 0;
        try
        {
            while (next < ordered.Length || pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (next < ordered.Length) pending.Add(ConnectOneAsync(ordered[next++], port, attempts.Token));
                // Wait for an attempt to finish, or for the delay before starting the next address.
                Task? stagger = next < ordered.Length ? Task.Delay(AttemptDelay, attempts.Token) : null;
                while (pending.Count > 0)
                {
                    Task done = stagger is null
                        ? await Task.WhenAny(pending).ConfigureAwait(false)
                        : await Task.WhenAny(pending.Append<Task>(stagger)).ConfigureAwait(false);
                    if (done == stagger) break;
                    var attempt = (Task<Socket>)done;
                    pending.Remove(attempt);
                    if (attempt.IsCompletedSuccessfully) return attempt.Result;
                    lastError = attempt.Exception?.InnerException ?? lastError;
                    if (next < ordered.Length) break; // failed fast: start the next address now
                }
            }
        }
        finally
        {
            attempts.Cancel();
            // Close any loser that connected at the same moment as the winner.
            foreach (var loser in pending)
                _ = loser.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    static async Task<Socket> ConnectOneAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Alternates address families, starting with the family of the first address (RFC 8305 §4).</summary>
    internal static IPAddress[] Interleave(IPAddress[] addresses)
    {
        var usable = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork
            || (a.AddressFamily == AddressFamily.InterNetworkV6 && Socket.OSSupportsIPv6)).ToArray();
        if (usable.Length == 0) return [];
        var first = usable.Where(a => a.AddressFamily == usable[0].AddressFamily).ToList();
        var second = usable.Where(a => a.AddressFamily != usable[0].AddressFamily).ToList();
        var result = new List<IPAddress>(usable.Length);
        for (int i = 0; i < Math.Max(first.Count, second.Count); i++)
        {
            if (i < first.Count) result.Add(first[i]);
            if (i < second.Count) result.Add(second[i]);
        }
        return [.. result];
    }
}
