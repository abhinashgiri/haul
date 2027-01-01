using System.Net.Sockets;
using System.Security.Authentication;
using Haul.Core.Net;
using Microsoft.Win32.SafeHandles;

namespace Haul.Core;

/// <summary>
/// FTP for the engine. Everything else (segments, re-splitting, resume state, speed limits, connection cap,
/// adaptive ramp, progress) is the same code as HTTP; only fetching one range differs:
/// each worker keeps its own logged-in control connection and, per range, sends REST &lt;start&gt; + RETR on a new
/// passive data connection. FTP can't ask for an end, so the worker stops reading when its range is done
/// (resetting the data connection, which the server answers with 426) — except for the file's last range,
/// which simply reads to the end so the server confirms the transfer.
/// </summary>
public sealed partial class SegmentedDownload
{
    async Task<FetchOutcome> FetchFtpAsync(Worker w, Uri target, int index, long start, byte[] buffer)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(w.Cts.Token);
        timeout.CancelAfter(Settings.Timeout);
        try
        {
            string path = FtpSession.PathOf(target);
            FtpSession? session;
            lock (_lock) session = w.Ftp;
            if (session is null || session.Broken)
            {
                session?.Dispose();
                session = await FtpSession.OpenAsync(target, Settings.Timeout, timeout.Token, Settings.Credential).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_finished || w.Retired) { session.Dispose(); return new(FetchResult.Stopped); }
                    w.Ftp = session;
                }
            }

            var data = await session.RetrieveAsync(path, _rangeMode ? start : 0, timeout.Token).ConfigureAwait(false);
            long fileEnd = Info!.Size is { } size ? size - 1 : long.MaxValue;
            while (true)
            {
                timeout.CancelAfter(Settings.Timeout);
                int read = await data.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    await session.FinishTransferAsync(timeout.Token).ConfigureAwait(false);
                    return new(FetchResult.BodyEnded);
                }

                long position, count;
                SafeFileHandle? file;
                lock (_lock)
                {
                    file = _file;
                    if (_finished || w.Retired || file is null) return new(FetchResult.Stopped);
                    var segment = _segments[index];
                    position = segment.Position;
                    count = read;
                    if (segment.End != long.MaxValue) count = Math.Max(0, Math.Min(count, segment.End - position + 1));
                }
                if (count > 0)
                {
                    try { RandomAccess.Write(file, buffer.AsSpan(0, (int)count), position); }
                    catch (ObjectDisposedException) { return new(FetchResult.Stopped); }
                    catch (Exception e)
                    {
                        lock (_lock) Stop(HaulException.IO(e.Message, e), keepPartial: true);
                        return new(FetchResult.Stopped);
                    }
                }

                bool segmentDone, lastRange;
                lock (_lock)
                {
                    if (_finished || w.Retired) return new(FetchResult.Stopped);
                    var segment = _segments[index];
                    segment.Received += count;
                    if (count > 0) { w.Failures = 0; w.GotBytes = true; w.BytesSinceDrop += count; }
                    ApplySpeedLimit(count);
                    segmentDone = _rangeMode && segment.IsDone;
                    lastRange = segment.End >= fileEnd;
                }
                if (segmentDone)
                {
                    // The file's last range: the next read should be the end of the data; let the server confirm it.
                    if (lastRange && count == read) continue;
                    await session.AbortTransferAsync().ConfigureAwait(false);
                    return new(FetchResult.SegmentDone);
                }
                await WaitWhileThrottled(w).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (w.Cts.IsCancellationRequested)
        {
            return new(FetchResult.Stopped);
        }
        catch (ObjectDisposedException) when (w.Cts.IsCancellationRequested)
        {
            return new(FetchResult.Stopped);
        }
        catch (Exception e) when (e is OperationCanceledException or HaulException or IOException or SocketException
                                      or AuthenticationException or ObjectDisposedException)
        {
            DropFtpSession(w);
            var error = e is OperationCanceledException
                ? HaulException.Network("The FTP server stopped sending data (timed out).")
                : FtpProber.Error(e);
            if (error.Kind is HaulErrorKind.LoginFailed or HaulErrorKind.NotHttp)
            {
                lock (_lock)
                {
                    // A wrong password won't get better by retrying; with other connections working it is most
                    // likely the server's per-user connection limit, which Retry handles.
                    if (_workers.Count <= 1)
                    {
                        Stop(error, keepPartial: true);
                        return new(FetchResult.Stopped);
                    }
                }
            }
            return new(FetchResult.Failed, error);
        }
    }

    void DropFtpSession(Worker w)
    {
        FtpSession? session;
        lock (_lock)
        {
            session = w.Ftp;
            w.Ftp = null;
        }
        session?.Dispose();
    }
}
