using System.IO.Pipes;
using System.Text;

namespace Haul.App;

/// <summary>
/// Only one Haul runs per user. A second launch (double-click, a haul:// link, "Haul.exe &lt;link&gt;") hands its
/// command line to the first one over a named pipe and exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    static readonly string Id = "Haul-" + Environment.UserName.Replace('\\', '_');
    readonly Mutex _mutex;
    readonly CancellationTokenSource _cts = new();
    public bool IsFirst { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(initiallyOwned: true, @"Local\" + Id, out bool created);
        IsFirst = created;
    }

    /// <summary>Sends the arguments to the running Haul. Returns false if it could not be reached.</summary>
    public static bool Forward(string[] args)
    {
        // Windows lets only the program the user just started come to the front; hand that right to the running Haul,
        // otherwise its window stays behind the others and only its taskbar button flashes.
        try { AllowSetForegroundWindow(-1); } catch (Exception) { }
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(1000);
                byte[] data = Encoding.UTF8.GetBytes(string.Join("\n", args) + "\n");
                pipe.Write(data);
                pipe.Flush();
                return true;
            }
            catch (Exception) { Thread.Sleep(300); }
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern int AllowSetForegroundWindow(int processId);

    /// <summary>Listens for forwarded command lines; <paramref name="received"/> runs on a background thread.</summary>
    public void Listen(Action<string[]> received)
    {
        var token = _cts.Token;
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(Id, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    var readTask = reader.ReadToEndAsync(token);
                    if (await Task.WhenAny(readTask, Task.Delay(5000, token)).ConfigureAwait(false) != readTask) continue;
                    string text = await readTask.ConfigureAwait(false);
                    if (text.Length > 64 * 1024) continue;
                    received(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                catch (OperationCanceledException) { return; }
                catch (Exception) { await Task.Delay(500, CancellationToken.None).ConfigureAwait(false); }
            }
        }, token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { if (IsFirst) _mutex.ReleaseMutex(); } catch (Exception) { }
        _mutex.Dispose();
    }
}
