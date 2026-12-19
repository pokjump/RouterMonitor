using System.IO;
using System.Text.Json;

namespace RouterMonitor.Wpf.Services;

/// <summary>
/// settings.json "AutoPriority": when a device named <see cref="DeviceName"/> (case ignored) is online
/// with IP <see cref="IpAddress"/>, the others are held to the given rates; when it has been gone for
/// <see cref="OfflineGraceSeconds"/>, the priority is removed. Both must match - e.g. a console that
/// comes up on a 169.254.x.x address first does not get it until DHCP gives it the right one.
/// </summary>
public sealed record AutoPriorityRule
{
    public bool Enabled { get; init; } = true;
    public string DeviceName { get; init; } = "";
    public string IpAddress { get; init; } = "";
    public int OthersDownloadKbps { get; init; } = 15000;
    public int OthersUploadKbps { get; init; } = 3000;
    public int OfflineGraceSeconds { get; init; } = 60;
}

/// <summary>
/// settings.json "InactiveExclusions": one entry hides matching devices from the inactive-device
/// lists (desktop and phone), so they are never offered for deletion. Every field that is filled in
/// must match (case ignored); empty/missing fields are ignored, and an entry with nothing filled in
/// matches nothing. Useful for a device whose name changes after the router forgets it, but whose
/// MAC / IP / port stays the same. <see cref="Note"/> is just a label for whoever edits the file.
/// </summary>
public sealed record InactiveExclusion
{
    public string? Note { get; init; }
    public string? Name { get; init; }
    public string? MacAddress { get; init; }
    public string? IpAddress { get; init; }
    /// <summary>Router interface, e.g. "ETH4" (matched against the device's "Połączenie" value).</summary>
    public string? Connection { get; init; }

    public bool Matches(RouterMonitor.Core.Models.NetworkDevice device)
    {
        var any = false;
        return Check(Name, device.Name, ref any)
            && Check(NormalizeMac(MacAddress), NormalizeMac(device.MacAddress), ref any)
            && Check(IpAddress, device.IpAddress, ref any)
            && Check(Connection, device.ConnectionType, ref any)
            && any;
    }

    private static bool Check(string? expected, string? actual, ref bool any)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return true;
        any = true;
        return actual is not null && string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeMac(string? mac) =>
        mac?.Replace("-", ":").Trim();
}

public sealed record AppSettings
{
    public string BaseAddress { get; init; } = "http://192.168.1.1";
    public string Username { get; init; } = "admin";
    public string Password { get; init; } = "";
    public int PollIntervalSeconds { get; init; } = 30;
    public string? RawDumpDirectory { get; init; }

    /// <summary>Serves a mobile web view of the app on the LAN (http://&lt;this PC's IP&gt;:WebServerPort).</summary>
    public bool WebServerEnabled { get; init; } = true;
    public int WebServerPort { get; init; } = 1234;

    /// <summary>PIN the phone must enter to open the web view; generated on first run if missing.</summary>
    public string? WebPin { get; init; }

    /// <summary>
    /// Optional: gives a device priority automatically while it is on the network under exactly this
    /// name and IP, and takes it away once it disconnects. Null = off (priority only by hand).
    /// </summary>
    public AutoPriorityRule? AutoPriority { get; init; }

    /// <summary>Devices never shown in the inactive-device lists (see <see cref="InactiveExclusion"/>).</summary>
    public IReadOnlyList<InactiveExclusion> InactiveExclusions { get; init; } = [];

    public bool IsExcludedFromInactive(RouterMonitor.Core.Models.NetworkDevice device) =>
        InactiveExclusions.Any(e => e is not null && e.Matches(device));

    public static string AppDataDirectory { get; } =
#if DEBUG
        // Lets a Debug build be tried against a throwaway folder instead of the real settings/history.
        Environment.GetEnvironmentVariable("ROUTERMONITOR_DATA_DIR") is { Length: > 0 } testDir ? testDir :
#endif
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RouterMonitor");

    public static string SettingsPath => Path.Combine(AppDataDirectory, "settings.json");

    public static string DatabasePath => Path.Combine(AppDataDirectory, "history.db");

    /// <summary>
    /// Loads settings.json from %AppData%\RouterMonitor, creating it with defaults on first run
    /// so the user has an obvious file to edit (credentials, poll interval, base address).
    /// </summary>
    public static AppSettings LoadOrCreateDefault()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                    return EnsureWebPin(loaded);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall through to in-memory defaults below; the settings file is a convenience,
            // not something the app should refuse to start over.
        }

        var defaults = new AppSettings { WebPin = GeneratePin() };
        TrySave(defaults);
        return defaults;
    }

    /// <summary>Older settings.json files predate the web view - give them a PIN and write it back so it stays stable.</summary>
    private static AppSettings EnsureWebPin(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.WebPin))
            return settings;

        var updated = settings with { WebPin = GeneratePin() };
        TrySave(updated);
        return updated;
    }

    /// <summary>
    /// Writes these settings to settings.json (via a temp file, so a failed write never leaves a
    /// half-written file). Throws IOException/UnauthorizedAccessException if it cannot be written.
    /// </summary>
    public void Save()
    {
        Directory.CreateDirectory(AppDataDirectory);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true,
            // Keep Polish letters readable for anyone who still opens the file by hand.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, SettingsPath, overwrite: true);
    }

    public static string GeneratePin() =>
        System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static void TrySave(AppSettings defaults)
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            var json = JsonSerializer.Serialize(defaults, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal - the app just runs with in-memory defaults for this session.
        }
    }
}
