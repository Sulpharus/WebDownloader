using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WebDownloader.Services;

/// <summary>
/// Native-messaging host for the browser extension. The browser starts "WebDownloader.exe chrome-extension://…/"
/// with stdin/stdout piped; each message is a 4-byte little-endian length plus UTF-8 JSON. This mode never
/// opens a window: it forwards the message to the running app over the single-instance pipe (starting the app
/// if needed), answers, and exits when the browser closes stdin.
/// </summary>
public static class NativeHost
{
    public const string HostName = "com.webdownloader.host";
    private const int MaxMessageBytes = 64 * 1024 * 1024;   // a whole page's HTML for "download all links"

    public static bool IsHostLaunch(string[] args) =>
        args.Length > 0 && args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);

    public static int Run()
    {
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            while (ReadMessage(stdin) is { } json)
                WriteMessage(stdout, Handle(json));
            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine(ex.Message); } catch { }
            return 1;
        }
    }

    private static string Handle(string json)
    {
        string type;
        try
        {
            using var doc = JsonDocument.Parse(json);
            type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        }
        catch (JsonException) { return Reply(false, "Invalid message"); }

        var version = typeof(NativeHost).Assembly.GetName().Version?.ToString(3);
        switch (type)
        {
            case "ping":
                return JsonSerializer.Serialize(new { ok = true, version, running = IsAppRunning() });
            case "add":
            case "scan":
                return Forward(json) ? Reply(true, null) : Reply(false, "WebDownloader did not start in time");
            default:
                return Reply(false, $"Unknown message type '{type}'");
        }
    }

    private static string Reply(bool ok, string? error) => JsonSerializer.Serialize(new { ok, error });

    private static bool IsAppRunning()
    {
        try
        {
            using var m = Mutex.OpenExisting(SingleInstance.MutexName);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Hands the message to the app; starts it (in the tray) first if it isn't running.</summary>
    private static bool Forward(string json)
    {
        var args = new[] { ExtensionBridge.Marker, json };
        if (!IsAppRunning()) StartApp();
        var deadline = Environment.TickCount64 + 20_000;
        while (Environment.TickCount64 < deadline)
        {
            if (SingleInstance.SendToPrimary(args)) return true;   // waits up to 3 s for the pipe itself
            Thread.Sleep(200);
        }
        return false;
    }

    /// <summary>
    /// Starts the app so it outlives this host. Chromium doesn't put hosts in a job object today, but if a browser or
    /// sandbox does, breaking away keeps the app alive when the host exits; where that is refused, start normally.
    /// </summary>
    private static void StartApp()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path");
        var cmd = new StringBuilder($"\"{exe}\" --minimized");
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000, CREATE_NEW_PROCESS_GROUP = 0x00000200, DETACHED_PROCESS = 0x00000008;
        if (CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_BREAKAWAY_FROM_JOB | CREATE_NEW_PROCESS_GROUP | DETACHED_PROCESS,
                IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
        {
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            return;
        }
        var error = Marshal.GetLastWin32Error();
        try { Console.Error.WriteLine($"Breakaway start failed ({new Win32Exception(error).Message}); starting normally."); } catch { }
        // Shell start: never inherits the browser's stdio pipes, which would keep the host "open" for the app's lifetime.
        Process.Start(new ProcessStartInfo(exe, "--minimized") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
    }

    private static string? ReadMessage(Stream input)
    {
        Span<byte> header = stackalloc byte[4];
        if (!ReadExactly(input, header)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes) throw new InvalidDataException($"Bad message length {length}");
        var body = new byte[length];
        if (!ReadExactly(input, body)) return null;
        return Encoding.UTF8.GetString(body);
    }

    private static bool ReadExactly(Stream input, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = input.Read(buffer[total..]);
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    private static void WriteMessage(Stream output, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        output.Write(header);
        output.Write(body);
        output.Flush();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmd, IntPtr procAttr, IntPtr threadAttr, bool inherit,
        uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
