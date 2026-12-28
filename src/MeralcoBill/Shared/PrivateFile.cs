using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeralcoBill.Shared;

/// <summary>Private files under the data dir (0600), written atomically (temp file + rename).</summary>
public static class PrivateFile
{
    public static JsonObject? ReadJson(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            Log.Warn($"{Path.GetFileName(path)} is damaged; ignoring it");
            return null;
        }
    }

    public static void WriteJson(string path, JsonObject value) => Write(path, stream =>
    {
        using var writer = new Utf8JsonWriter(stream);
        value.WriteTo(writer);
    });

    public static void WriteBytes(string path, byte[] value) => Write(path, stream => stream.Write(value));

    private static void Write(string path, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var stream = new FileStream(tmp, options))
        {
            write(stream);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
