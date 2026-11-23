using System.IO;
using System.Text.Json;

namespace RouterMonitor.Wpf.Services;

/// <summary>
/// The priority device as the user chose it. Kept by the app (priority.json in %AppData%\RouterMonitor),
/// not only in the router, because in auto mode the router entries are removed while the device is
/// away - something has to remember them so they can be put back when it comes back.
/// </summary>
public sealed record PriorityConfig(string Mac, string? Name, int OthersDownloadKbps, int OthersUploadKbps, bool Auto)
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RouterMonitor", "priority.json");

    public static PriorityConfig? Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<PriorityConfig>(File.ReadAllText(FilePath)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Saves, or with null deletes, the stored choice.</summary>
    public static void Save(PriorityConfig? config)
    {
        try
        {
            if (config is null)
            {
                File.Delete(FilePath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: the router entries still exist, only auto mode loses its memory on restart.
        }
    }
}
