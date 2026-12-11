using Microsoft.Extensions.Logging;
using RouterMonitor.Core;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.Services;

/// <summary>One row of the "Limity" view: an online device and/or a device that has a limit or priority.</summary>
public sealed record RateLimitEntry(string Mac, string Name, string? IpAddress, bool IsOnline, int? DownloadKbps, int? UploadKbps, bool IsPriority, bool IsBlocked);

/// <summary>The priority device as shown in the UI (name resolved from the device list).</summary>
public sealed record PriorityInfo(string Mac, string Name, string? IpAddress, bool IsOnline, int? OthersDownloadKbps, int? OthersUploadKbps);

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
    private DevicePriority? _priority;
    private IReadOnlyList<DeviceBlock> _blocks = [];
    private IReadOnlyList<NetworkDevice> _onlineDevices = [];
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private int _ipSyncRunning;

    private readonly AutoPriorityRule? _autoRule;
    private string? _autoMac;                       // MAC of the device last seen matching the rule
    private DateTime _autoLastMatch = DateTime.UtcNow; // grace also at startup, in case the first poll is incomplete
    private DateTime _autoRetryAfter = DateTime.MinValue;

    /// <summary>Raised (on a background thread) whenever the cached limits change.</summary>
    public event Action? Changed;

    public RateLimitService(IRouterProvider provider, PollingService polling, ILogger<RateLimitService> logger, AutoPriorityRule? autoPriority = null)
    {
        _provider = provider;
        _logger = logger;
        _autoRule = autoPriority is { Enabled: true } r && !string.IsNullOrWhiteSpace(r.DeviceName) && !string.IsNullOrWhiteSpace(r.IpAddress)
            ? r with { DeviceName = r.DeviceName.Trim(), IpAddress = r.IpAddress.Trim() }
            : null;
        if (_autoRule is not null)
            _logger.LogInformation("Automatyczny priorytet: {Name} ({Ip}), pozostałe urządzenia max ↓ {Down} kbps, ↑ {Up} kbps.",
                _autoRule.DeviceName, _autoRule.IpAddress, _autoRule.OthersDownloadKbps, _autoRule.OthersUploadKbps);
        polling.DataUpdated += (_, devices) => OnDevicesUpdated(devices);
    }

    public bool IsLoaded => _limits is not null;

    public IReadOnlyList<RateLimitEntry> GetEntries()
    {
        lock (_stateLock)
        {
            var limits = (_limits ?? []).ToDictionary(l => l.Mac, StringComparer.OrdinalIgnoreCase);
            var priorityMac = _priority?.Mac;
            bool IsPriority(string mac) => string.Equals(mac, priorityMac, StringComparison.OrdinalIgnoreCase);
            var blocked = _blocks.Select(b => b.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rows = new List<RateLimitEntry>();

            foreach (var device in _onlineDevices.Where(d => !string.IsNullOrWhiteSpace(d.MacAddress)))
            {
                limits.Remove(device.MacAddress!, out var limit);
                rows.Add(new RateLimitEntry(device.MacAddress!, device.Name, CleanIp(device.IpAddress), true,
                    limit?.DownloadKbps, limit?.UploadKbps, IsPriority(device.MacAddress!), blocked.Contains(device.MacAddress!)));
            }

            foreach (var limit in limits.Values)
                rows.Add(new RateLimitEntry(limit.Mac, _names.GetValueOrDefault(limit.Mac) ?? limit.Mac, limit.IpAddress, false,
                    limit.DownloadKbps, limit.UploadKbps, IsPriority(limit.Mac), blocked.Contains(limit.Mac)));

            if (_priority is not null && !rows.Any(r => r.IsPriority))
                rows.Add(new RateLimitEntry(_priority.Mac, _names.GetValueOrDefault(_priority.Mac) ?? _priority.Mac, _priority.IpAddress, false,
                    null, null, true, blocked.Contains(_priority.Mac)));

            foreach (var block in _blocks.Where(b => !rows.Any(r => string.Equals(r.Mac, b.Mac, StringComparison.OrdinalIgnoreCase))))
                rows.Add(new RateLimitEntry(block.Mac, _names.GetValueOrDefault(block.Mac) ?? block.Mac, block.IpAddress, false,
                    null, null, false, true));

            return rows
                .OrderByDescending(r => r.IsBlocked)
                .ThenByDescending(r => r.IsPriority)
                .ThenByDescending(r => r.DownloadKbps is not null || r.UploadKbps is not null)
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    public PriorityInfo? GetPriority()
    {
        lock (_stateLock)
        {
            if (_priority is null)
                return null;
            var device = _onlineDevices.FirstOrDefault(d => string.Equals(d.MacAddress, _priority.Mac, StringComparison.OrdinalIgnoreCase));
            return new PriorityInfo(_priority.Mac, device?.Name ?? _names.GetValueOrDefault(_priority.Mac) ?? _priority.Mac,
                _priority.IpAddress, device is not null, _priority.OthersDownloadKbps, _priority.OthersUploadKbps);
        }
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

    /// <summary>Gives <paramref name="mac"/> priority: all other devices together are held to the given rates.</summary>
    public async Task SetPriorityAsync(string mac, int othersDownloadKbps, int othersUploadKbps, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var ip = CurrentIp(mac)
                ?? throw new InvalidOperationException("Urządzenie musi być teraz w sieci, żeby dać mu priorytet (potrzebny jest jego adres IP).");
            await _provider.SetPriorityAsync(mac, ip, othersDownloadKbps, othersUploadKbps, cancellationToken);
        }
        finally
        {
            await ReloadAfterChangeAsync();
            _gate.Release();
        }
    }

    /// <summary>Cuts off (or with <paramref name="blocked"/> false, restores) the device's internet access.</summary>
    public async Task SetBlockedAsync(string mac, bool blocked, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (blocked)
            {
                var ip = CurrentIp(mac)
                    ?? throw new InvalidOperationException("Urządzenie musi być teraz w sieci, żeby je zablokować (potrzebny jest jego adres IP).");
                await _provider.BlockDeviceAsync(mac, ip, cancellationToken);
            }
            else
            {
                await _provider.UnblockDeviceAsync(mac, cancellationToken);
            }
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
        var blocks = await _provider.GetBlockedDevicesAsync(cancellationToken);
        lock (_stateLock)
        {
            _limits = limits;
            _priority = priority;
            _blocks = blocks;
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
            return _limits?.FirstOrDefault(l => string.Equals(l.Mac, mac, StringComparison.OrdinalIgnoreCase))?.IpAddress
                ?? _blocks.FirstOrDefault(b => string.Equals(b.Mac, mac, StringComparison.OrdinalIgnoreCase))?.IpAddress
                ?? (string.Equals(_priority?.Mac, mac, StringComparison.OrdinalIgnoreCase) ? _priority!.IpAddress : null);
        }
    }

    private void OnDevicesUpdated(IReadOnlyList<NetworkDevice> devices)
    {
        lock (_stateLock)
        {
            _onlineDevices = devices;
            foreach (var d in devices.Where(d => d.MacAddress is not null))
                _names[d.MacAddress!] = d.Name;
        }

        Changed?.Invoke();
        _ = SyncMovedDevicesAsync();
    }

    /// <summary>Moves blocks/limits/priority whose device came back on a different IP; also loads them on first poll.</summary>
    private async Task SyncMovedDevicesAsync()
    {
        if (Interlocked.Exchange(ref _ipSyncRunning, 1) == 1)
            return;

        try
        {
            if (_limits is null)
                await RefreshAsync();

            List<(DeviceRateLimit Limit, string NewIp)> moved;
            DevicePriority? movedPriority = null;
            List<DeviceBlock> movedBlocks;
            lock (_stateLock)
            {
                moved = (_limits ?? [])
                    .Select(l => (Limit: l, NewIp: CurrentIpUnlocked(l.Mac)))
                    .Where(x => x.NewIp is not null && x.NewIp != x.Limit.IpAddress)
                    .Select(x => (x.Limit, x.NewIp!))
                    .ToList();

                if (_priority is { OthersDownloadKbps: not null, OthersUploadKbps: not null }
                    && !IsAutoManagedUnlocked(_priority)
                    && CurrentIpUnlocked(_priority.Mac) is { } priorityIp && priorityIp != _priority.IpAddress)
                    movedPriority = _priority;

                movedBlocks = _blocks
                    .Where(b => CurrentIpUnlocked(b.Mac) is { } newIp && newIp != b.IpAddress)
                    .ToList();
            }

            // Blocks first: a blocked device on a new IP would otherwise be back online.
            foreach (var block in movedBlocks)
            {
                _logger.LogWarning("Zablokowane urządzenie {Mac} zmieniło adres IP z {Old} - przenoszenie blokady.", block.Mac, block.IpAddress);
                await SetBlockedAsync(block.Mac, true);
            }

            foreach (var (limit, newIp) in moved)
            {
                _logger.LogWarning("Urządzenie {Mac} zmieniło adres IP z {Old} na {New} - przenoszenie limitu.", limit.Mac, limit.IpAddress, newIp);
                await SetAsync(limit.Mac, limit.DownloadKbps, limit.UploadKbps);
            }

            if (movedPriority is not null)
            {
                _logger.LogWarning("Urządzenie z priorytetem {Mac} zmieniło adres IP z {Old} - przenoszenie priorytetu.",
                    movedPriority.Mac, movedPriority.IpAddress);
                await SetPriorityAsync(movedPriority.Mac, movedPriority.OthersDownloadKbps!.Value, movedPriority.OthersUploadKbps!.Value);
            }

            if (_limits is not null)
                await SyncAutoPriorityAsync();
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
    /// settings.json AutoPriority: priority on while a device with exactly that name and IP is online,
    /// off once it has been gone for the grace period. A failed attempt is retried after 2 minutes.
    /// </summary>
    private async Task SyncAutoPriorityAsync()
    {
        var rule = _autoRule;
        if (rule is null || DateTime.UtcNow < _autoRetryAfter)
            return;

        NetworkDevice? match;
        bool apply = false, remove = false;
        lock (_stateLock)
        {
            match = _onlineDevices.FirstOrDefault(d =>
                d.IsConnected != false
                && !string.IsNullOrWhiteSpace(d.MacAddress)
                && string.Equals(d.Name?.Trim(), rule.DeviceName, StringComparison.OrdinalIgnoreCase)
                && CleanIp(d.IpAddress) == rule.IpAddress);

            if (match is not null)
            {
                _autoMac = match.MacAddress;
                _autoLastMatch = DateTime.UtcNow;
                apply = _priority is null
                        || !string.Equals(_priority.Mac, match.MacAddress, StringComparison.OrdinalIgnoreCase)
                        || _priority.IpAddress != rule.IpAddress
                        || _priority.OthersDownloadKbps != rule.OthersDownloadKbps
                        || _priority.OthersUploadKbps != rule.OthersUploadKbps;
            }
            else
            {
                remove = _priority is not null && IsAutoManagedUnlocked(_priority)
                         && DateTime.UtcNow - _autoLastMatch >= TimeSpan.FromSeconds(Math.Max(0, rule.OfflineGraceSeconds));
            }
        }

        try
        {
            if (apply)
            {
                _logger.LogWarning("Automatyczny priorytet: {Name} połączony ({Ip}) - włączanie priorytetu.", rule.DeviceName, rule.IpAddress);
                await SetPriorityAsync(match!.MacAddress!, rule.OthersDownloadKbps, rule.OthersUploadKbps);
            }
            else if (remove)
            {
                _logger.LogWarning("Automatyczny priorytet: {Name} ({Ip}) rozłączony - wyłączanie priorytetu.", rule.DeviceName, rule.IpAddress);
                await RemovePriorityAsync();
            }
        }
        catch (Exception ex)
        {
            _autoRetryAfter = DateTime.UtcNow.AddMinutes(2);
            _logger.LogError(ex, "Automatyczny priorytet: nie udało się {Action} priorytetu - ponowna próba za 2 min.", apply ? "włączyć" : "wyłączyć");
        }
    }

    /// <summary>The router's priority belongs to the AutoPriority rule (its IP, or the device that matched it).</summary>
    private bool IsAutoManagedUnlocked(DevicePriority priority) =>
        _autoRule is not null
        && (priority.IpAddress == _autoRule.IpAddress
            || string.Equals(priority.Mac, _autoMac, StringComparison.OrdinalIgnoreCase));

    private string? CurrentIpUnlocked(string mac)
    {
        var device = _onlineDevices.FirstOrDefault(d => string.Equals(d.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
        return device is null ? null : CleanIp(device.IpAddress);
    }

    /// <summary>"192.168.1.38 (DHCP)" → "192.168.1.38".</summary>
    private static string? CleanIp(string? ip) =>
        string.IsNullOrWhiteSpace(ip) ? null : ip.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
}
