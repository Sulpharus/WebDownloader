using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WebDownloader.Core;

namespace WebDownloader.Services;

/// <summary>
/// One running instance per user. A second launch (e.g. "WebDownloader.exe https://…") hands its
/// arguments to the first over a named pipe and exits.
/// </summary>
public static class SingleInstance
{
    /// <summary>Also referenced by the installer (AppMutex) to detect a running app.</summary>
    public const string MutexName = "WebDownloader-9B4E7C21-single-instance";

    private static readonly string PipeName = $"WebDownloader-9B4E7C21-{Environment.UserName}";
    private static Mutex? _mutex;

    public static bool TryAcquire()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        return createdNew;
    }

    public static bool SendToPrimary(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(3000);
            var payload = Encoding.UTF8.GetBytes(string.Join("\n", args));
            client.Write(payload, 0, payload.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Listen(Action<string[]> onArgs, CancellationToken ct)
    {
        Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var text = await reader.ReadToEndAsync(ct);
                    onArgs(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Log.Error("Single-instance pipe failed", ex);
                    await Task.Delay(1000, CancellationToken.None);
                }
            }
        }, ct);
    }
}
