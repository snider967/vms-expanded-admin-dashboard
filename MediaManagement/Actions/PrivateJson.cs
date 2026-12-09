using System.Text.Json;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions;

// Small private JSON files beside the Media Management settings: owner-only, size-limited, atomic replace.
internal static class PrivateJson
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static T? Read<T>(string directory, string name, int maximumBytes) where T : class
    {
        var path = Path.Combine(directory, name);
        try
        {
            PrivateMediaFiles.VerifyDirectory(directory);
            PrivateMediaFiles.VerifyFile(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > maximumBytes) throw new InvalidDataException();
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void Write<T>(string directory, string name, T value, int maximumBytes)
    {
        PrivateMediaFiles.EnsureDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = PrivateMediaFiles.CreateFile(temporary))
            {
                JsonSerializer.Serialize(stream, value, Json);
                if (stream.Length > maximumBytes) throw new InvalidDataException();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path.Combine(directory, name), overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
