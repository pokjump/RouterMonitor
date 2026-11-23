using Microsoft.Extensions.Logging;
using RouterMonitor.Core;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.Services;

/// <summary>One row of the "Limity" view: an online device and/or a device that has a limit or priority.</summary>
public sealed record RateLimitEntry(string Mac, string Name, string? IpAddress, bool IsOnline, int? DownloadKbps, int? UploadKbps, bool IsPriority);

/// <summary>
/// The priority device as shown in the UI. <see cref="IsActive"/>: the router currently holds the other
/// devices back. <see cref="Auto"/>: only while the device is on the network.
/// </summary>
public sealed record PriorityInfo(string Mac, string Name, string? IpAddress, bool IsOnline, int OthersDownloadKbps, int OthersUploadKbps,
    bool IsActive, bool Auto);

/// <summary>
/// Shared by the desktop window and the phone web view. Caches the router's speed limits and the
/// priority device (reading them takes several slow page loads) and keeps them pointed at the right
/// device: the router's rules match by IP, so when such a device shows up on a different IP, the
/// rules are moved.
/// </summary>
public sealed class RateLimitService
{
    private readonly IRouterProvider _provider;
    private readonly ILogger<RateLimitService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();

    private IReadOnlyList<DeviceRateLimit>? _limits;
    private DevicePriority? _priority;          // what the router holds
    private PriorityConfig? _priorityConfig = PriorityConfig.Load(); // what the user chose
    private DateTime _priorityLastSeen = DateTime.UtcNow;
    private DateTime _priorityRetryAfter = DateTime.MinValue;

    /// <summary>In auto mode, how long the device must be gone before the others are released (it can drop off Wi-Fi/standby briefly).</summary>
    private static readonly TimeSpan AutoOfflineGrace = TimeSpan.FromMinutes(3);
    private IReadOnlyList<NetworkDevice> _onlineDevices = [];
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private int _ipSyncRunning;

    /// <summary>Raised (on a background thread) whenever the cached limits change.</summary>
    public event Action? Changed;

    public RateLimitService(IRouterProvider provider, PollingService polling, ILogger<RateLimitService> logger)
    {
        _provider = provider;
        _logger = logger;
        polling.DataUpdated += (_, devices) => OnDevicesUpdated(devices);
    }

    public bool IsLoaded => _limits is not null;

    public IReadOnlyList<RateLimitEntry> GetEntries()
    {
        lock (_stateLock)
        {
            var limits = (_limits ?? []).ToDictionary(l => l.Mac, StringComparer.OrdinalIgnoreCase);
            var priorityMac = _priorityConfig?.Mac ?? _priority?.Mac;
            bool IsPriority(string mac) => string.Equals(mac, priorityMac, StringComparison.OrdinalIgnoreCase);
            var rows = new List<RateLimitEntry>();

            foreach (var device in _onlineDevices.Where(d => !string.IsNullOrWhiteSpace(d.MacAddress)))
            {
                limits.Remove(device.MacAddress!, out var limit);
                rows.Add(new RateLimitEntry(device.MacAddress!, device.Name, CleanIp(device.IpAddress), true,
                    limit?.DownloadKbps, limit?.UploadKbps, IsPriority(device.MacAddress!)));
            }

            foreach (var limit in limits.Values)
                rows.Add(new RateLimitEntry(limit.Mac, _names.GetValueOrDefault(limit.Mac) ?? limit.Mac, limit.IpAddress, false,
                    limit.DownloadKbps, limit.UploadKbps, IsPriority(limit.Mac)));

            if (priorityMac is not null && !rows.Any(r => r.IsPriority))
                rows.Add(new RateLimitEntry(priorityMac, _names.GetValueOrDefault(priorityMac) ?? _priorityConfig?.Name ?? priorityMac,
                    _priority?.IpAddress, false, null, null, true));

            return rows
                .OrderByDescending(r => r.IsPriority)
                .ThenByDescending(r => r.DownloadKbps is not null || r.UploadKbps is not null)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    public PriorityInfo? GetPriority()
    {
        lock (_stateLock)
        {
            var config = _priorityConfig;
            if (config is null)
                return null;
            var device = OnlineDevice(config.Mac);
            var active = _priority is not null && string.Equals(_priority.Mac, config.Mac, StringComparison.OrdinalIgnoreCase);
            return new PriorityInfo(config.Mac, device?.Name ?? _names.GetValueOrDefault(config.Mac) ?? config.Name ?? config.Mac,
                CleanIp(device?.IpAddress) ?? _priority?.IpAddress, device is not null,
                config.OthersDownloadKbps, config.OthersUploadKbps, active, config.Auto);
        }
    }

    /// <summary>Switches auto mode for the current priority device; the router follows on the next poll.</summary>
    public void SetPriorityAuto(bool auto)
    {
        lock (_stateLock)
        {
            if (_priorityConfig is null || _priorityConfig.Auto == auto)
                return;
            _priorityConfig = _priorityConfig with { Auto = auto };
            _priorityLastSeen = DateTime.UtcNow;
            _priorityRetryAfter = DateTime.MinValue;
            PriorityConfig.Save(_priorityConfig);
        }
        _logger.LogWarning("Priorytet: tryb automatyczny {State}.", auto ? "włączony" : "wyłączony");
        Changed?.Invoke();
        _ = SyncMovedDevicesAsync();
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await ReloadAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sets (or with both null, removes) the limit for an online device or one that already has a limit.</summary>
    public async Task SetAsync(string mac, int? downloadKbps, int? uploadKbps, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (downloadKbps is null && uploadKbps is null)
            {
                await _provider.RemoveRateLimitAsync(mac, cancellationToken);
            }
            else
            {
                var ip = CurrentIp(mac)
                    ?? throw new InvalidOperationException("Urządzenie musi być teraz w sieci, żeby ustawić mu limit (potrzebny jest jego adres IP).");
                await _provider.SetRateLimitAsync(mac, ip, downloadKbps, uploadKbps, cancellationToken);
            }
        }
        finally
        {
            await ReloadAfterChangeAsync();
            _gate.Release();
        }
    }

    public Task RemoveAsync(string mac, CancellationToken cancellationToken = default) => SetAsync(mac, null, null, cancellationToken);

    /// <summary>
    /// Gives <paramref name="mac"/> priority: all other devices together are held to the given rates -
    /// right away if it is on the network, otherwise as soon as it shows up.
    /// </summary>
    public async Task SetPriorityAsync(string mac, int othersDownloadKbps, int othersUploadKbps, bool auto, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string? ip;
            lock (_stateLock)
            {
                _priorityConfig = new PriorityConfig(mac, _names.GetValueOrDefault(mac), othersDownloadKbps, othersUploadKbps, auto);
                _priorityLastSeen = DateTime.UtcNow;
                _priorityRetryAfter = DateTime.MinValue;
                PriorityConfig.Save(_priorityConfig);
                ip = CleanIp(OnlineDevice(mac)?.IpAddress);
            }

            if (ip is not null)
                await _provider.SetPriorityAsync(mac, ip, othersDownloadKbps, othersUploadKbps, cancellationToken);
            else if (_priority is not null)
                await _provider.RemovePriorityAsync(cancellationToken); // a previous device's entries; this one isn't here yet
        }
        finally
        {
            await ReloadAfterChangeAsync();
            _gate.Release();
        }
    }

    public async Task RemovePriorityAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            lock (_stateLock)
            {
                _priorityConfig = null;
                PriorityConfig.Save(null);
            }
            await _provider.RemovePriorityAsync(cancellationToken);
        }
        finally
        {
            await ReloadAfterChangeAsync();
            _gate.Release();
        }
    }

    /// <summary>Re-read even after a failure: a half-applied change must show up as it really is.</summary>
    private async Task ReloadAfterChangeAsync()
    {
        try
        {
            await ReloadAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nie udało się odświeżyć listy limitów po zmianie.");
        }
    }

    private async Task ReloadAsync(CancellationToken cancellationToken)
    {
        var limits = await _provider.GetRateLimitsAsync(cancellationToken);
        var priority = await _provider.GetPriorityAsync(cancellationToken);
        lock (_stateLock)
        {
            _limits = limits;
            _priority = priority;

            // Set up before auto mode existed (or priority.json was lost): adopt what the router holds.
            if (_priorityConfig is null && priority is { OthersDownloadKbps: { } down, OthersUploadKbps: { } up })
            {
                _priorityConfig = new PriorityConfig(priority.Mac, _names.GetValueOrDefault(priority.Mac), down, up, Auto: false);
                PriorityConfig.Save(_priorityConfig);
            }
        }
        Changed?.Invoke();
    }

    private string? CurrentIp(string mac)
    {
        lock (_stateLock)
        {
            var device = _onlineDevices.FirstOrDefault(d => string.Equals(d.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
            if (device is not null)
                return CleanIp(device.IpAddress);
            return _limits?.FirstOrDefault(l => string.Equals(l.Mac, mac, StringComparison.OrdinalIgnoreCase))?.IpAddress;
        }
    }

    private void OnDevicesUpdated(IReadOnlyList<NetworkDevice> devices)
    {
        lock (_stateLock)
        {
            _onlineDevices = devices;
            foreach (var d in devices.Where(d => d.MacAddress is not null))
                _names[d.MacAddress!] = d.Name;
            if (_priorityConfig is not null && OnlineDevice(_priorityConfig.Mac) is not null)
                _priorityLastSeen = DateTime.UtcNow;
        }

        Changed?.Invoke();
        _ = SyncMovedDevicesAsync();
    }

    /// <summary>Moves limits/priority whose device came back on a different IP; also loads them on first poll.</summary>
    private async Task SyncMovedDevicesAsync()
    {
        if (Interlocked.Exchange(ref _ipSyncRunning, 1) == 1)
            return;

        try
        {
            if (_limits is null)
                await RefreshAsync();

            List<(DeviceRateLimit Limit, string NewIp)> moved;
            lock (_stateLock)
            {
                moved = (_limits ?? [])
                    .Select(l => (Limit: l, NewIp: CurrentIpUnlocked(l.Mac)))
                    .Where(x => x.NewIp is not null && x.NewIp != x.Limit.IpAddress)
                    .Select(x => (x.Limit, x.NewIp!))
                    .ToList();
            }

            foreach (var (limit, newIp) in moved)
            {
                _logger.LogWarning("Urządzenie {Mac} zmieniło adres IP z {Old} na {New} - przenoszenie limitu.", limit.Mac, limit.IpAddress, newIp);
                await SetAsync(limit.Mac, limit.DownloadKbps, limit.UploadKbps);
            }

            if (_limits is not null)
                await SyncPriorityAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zsynchronizować limitów prędkości z routerem.");
        }
        finally
        {
            Interlocked.Exchange(ref _ipSyncRunning, 0);
        }
    }

    /// <summary>
    /// Makes the router follow the user's choice: put the priority in place when the device is on the
    /// network (or moved to another IP), and in auto mode take it out once the device has been gone
    /// for <see cref="AutoOfflineGrace"/>.
    /// </summary>
    private async Task SyncPriorityAsync()
    {
        PriorityConfig? config;
        string? ip;
        bool active, stale;
        lock (_stateLock)
        {
            config = _priorityConfig;
            if (config is null || DateTime.UtcNow < _priorityRetryAfter)
                return;
            ip = CurrentIpUnlocked(config.Mac);
            active = _priority is not null && string.Equals(_priority.Mac, config.Mac, StringComparison.OrdinalIgnoreCase);
            stale = active && (_priority!.IpAddress != ip || _priority.OthersDownloadKbps != config.OthersDownloadKbps
                               || _priority.OthersUploadKbps != config.OthersUploadKbps);
        }

        try
        {
            if (ip is not null && (!active || stale))
            {
                _logger.LogWarning("Priorytet: {Name} jest w sieci ({Ip}) - włączanie ograniczenia pozostałych urządzeń.", config.Name ?? config.Mac, ip);
                await SetPriorityAsync(config.Mac, config.OthersDownloadKbps, config.OthersUploadKbps, config.Auto);
            }
            else if (ip is null && active && config.Auto && DateTime.UtcNow - _priorityLastSeen >= AutoOfflineGrace)
            {
                _logger.LogWarning("Priorytet: {Name} poza siecią od {Minutes} min - pozostałe urządzenia bez ograniczeń.",
                    config.Name ?? config.Mac, (int)AutoOfflineGrace.TotalMinutes);
                await _gate.WaitAsync();
                try
                {
                    await _provider.RemovePriorityAsync();
                }
                finally
                {
                    await ReloadAfterChangeAsync();
                    _gate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            // Every poll would retry a multi-minute router change straight away - back off instead.
            lock (_stateLock)
                _priorityRetryAfter = DateTime.UtcNow.AddMinutes(2);
            _logger.LogError(ex, "Priorytet: nie udało się dostosować reguł w routerze.");
        }
    }

    private NetworkDevice? OnlineDevice(string mac) =>
        _onlineDevices.FirstOrDefault(d => string.Equals(d.MacAddress, mac, StringComparison.OrdinalIgnoreCase));

    private string? CurrentIpUnlocked(string mac)
    {
        var device = _onlineDevices.FirstOrDefault(d => string.Equals(d.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
        return device is null ? null : CleanIp(device.IpAddress);
    }

    /// <summary>"192.168.1.38 (DHCP)" → "192.168.1.38".</summary>
    private static string? CleanIp(string? ip) =>
        string.IsNullOrWhiteSpace(ip) ? null : ip.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
}
