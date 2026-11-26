using RouterMonitor.Core.Models;

namespace RouterMonitor.Core;

/// <summary>
/// Abstraction over "a home router's web admin panel", so other router models/firmwares
/// can be added later without touching the UI or data layers.
/// </summary>
public interface IRouterProvider
{
    Task LoginAsync(CancellationToken cancellationToken = default);

    Task<RouterOverview> GetOverviewAsync(CancellationToken cancellationToken = default);

    /// <summary>Devices currently on the network (excludes ones the router only remembers but that are offline).</summary>
    Task<IReadOnlyList<NetworkDevice>> GetDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Every device the router has ever seen, connected or not - for device-list management/cleanup.</summary>
    Task<IReadOnlyList<NetworkDevice>> GetAllKnownDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes a device from the router's known-devices list (requires <see cref="NetworkDevice.HostId"/>).</summary>
    Task DeleteDeviceAsync(int hostId, CancellationToken cancellationToken = default);

    Task<WanStatus> GetWanStatusAsync(CancellationToken cancellationToken = default);

    Task<WifiStatus> GetWifiAsync(CancellationToken cancellationToken = default);

    /// <summary>Reboots the router. The session will be invalid afterwards since the device restarts.</summary>
    Task RebootAsync(CancellationToken cancellationToken = default);

    /// <summary>Per-device speed limits this app has set up in the router (its own QoS entries only).</summary>
    Task<IReadOnlyList<DeviceRateLimit>> GetRateLimitsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates the speed limit for the device with <paramref name="mac"/>, matched by its
    /// current <paramref name="ipAddress"/>. A null rate removes the limit in that direction.
    /// </summary>
    Task SetRateLimitAsync(string mac, string ipAddress, int? downloadKbps, int? uploadKbps, CancellationToken cancellationToken = default);

    /// <summary>Removes every speed-limit entry this app created for the device.</summary>
    Task RemoveRateLimitAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>The priority device this app has set up in the router, or null when none.</summary>
    Task<DevicePriority?> GetPriorityAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the device with <paramref name="mac"/> (at <paramref name="ipAddress"/>) priority by holding
    /// all other devices together to the given rates. Replaces any previous priority device.
    /// </summary>
    Task SetPriorityAsync(string mac, string ipAddress, int othersDownloadKbps, int othersUploadKbps, CancellationToken cancellationToken = default);

    /// <summary>Removes the priority device's entries (other devices are no longer held back).</summary>
    Task RemovePriorityAsync(CancellationToken cancellationToken = default);

    /// <summary>Devices whose internet access this app has blocked in the router.</summary>
    Task<IReadOnlyList<DeviceBlock>> GetBlockedDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cuts off internet access (both directions) for the device with <paramref name="mac"/>, matched by
    /// its current <paramref name="ipAddress"/>. Traffic inside the home network keeps working.
    /// </summary>
    Task BlockDeviceAsync(string mac, string ipAddress, CancellationToken cancellationToken = default);

    /// <summary>Removes the block this app set up for the device.</summary>
    Task UnblockDeviceAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>The router's Wi-Fi networks (2.4 GHz, 5 GHz) with their on/off state.</summary>
    Task<IReadOnlyList<WifiRadio>> GetWifiRadiosAsync(CancellationToken cancellationToken = default);

    /// <summary>Turns the Wi-Fi network <paramref name="id"/> (see <see cref="WifiRadio.Id"/>) on or off.</summary>
    Task SetWifiRadioEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every flow currently in the router's connection table with its byte counters so far. Two
    /// snapshots diffed per flow give each device's current internet throughput.
    /// </summary>
    Task<IReadOnlyList<ConnectionCounter>> GetConnectionCountersAsync(CancellationToken cancellationToken = default);

    Task LogoutAsync(CancellationToken cancellationToken = default);
}
