using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsoleCowboy.Core.Storage;

internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        // Local, hand-editable file (never embedded in HTML): keep characters like + & < > ' readable.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Null if there is no such file. One that is there but blank is broken, as any other that isn't JSON.</summary>
    public static T? Read<T>(string path) where T : class => ReadBytes(path) is { } bytes ? Parse<T>(bytes) : null;

    /// <summary>The file's content, or null if there is no such file.</summary>
    public static byte[]? ReadBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static T? Parse<T>(byte[] bytes) where T : class
    {
        using var reader = new StreamReader(new MemoryStream(bytes)); // an editor may have saved it as UTF-16
        return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), Options);
    }

    /// <summary>
    /// Writes atomically: temp file in the same directory, then replace. The temp file is on the disk before it replaces
    /// anything, so a power loss can't leave an empty file. Returns what was written.
    /// </summary>
    public static byte[] Write<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Options));
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return bytes;
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }
    }
}
