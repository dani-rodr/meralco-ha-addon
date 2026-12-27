using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeralcoBill.Shared;

/// <summary>Private JSON files under the data dir (0600), written atomically (temp file + rename).</summary>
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

    public static void WriteJson(string path, JsonObject value)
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
            using var writer = new Utf8JsonWriter(stream);
            value.WriteTo(writer);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
