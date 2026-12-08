using System.Text.Json;

namespace WebDownloader.Core;

/// <summary>Crash-safe JSON files: write to .tmp, fsync, then atomically replace (keeping a .bak).</summary>
public static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }, // still reads numeric values
    };

    public static T? Read<T>(string path) where T : class
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                using var fs = File.OpenRead(candidate);
                var value = JsonSerializer.Deserialize<T>(fs, Options);
                if (value is not null) return value;
            }
            catch (Exception ex)
            {
                Log.Error($"Could not read {candidate}", ex);
            }
        }
        return null;
    }

    public static void Write<T>(string path, T value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, value, Options);
            fs.Flush(flushToDisk: true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }
}
