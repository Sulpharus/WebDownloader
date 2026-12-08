namespace WebDownloader.Core;

/// <summary>Tiny append-only file log, rotated at 1 MB. Never throws.</summary>
public static class Log
{
    private static readonly object Sync = new();
    private static string? _path;

    public static void Init(string directory)
    {
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            _path = Path.Combine(directory, "webdownloader.log");
        }
        catch { _path = null; }
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        if (_path is null) return;
        lock (Sync)
        {
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Move(_path, _path + ".old", overwrite: true);
                File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
            catch { /* logging must never take the app down */ }
        }
    }
}
