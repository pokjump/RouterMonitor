using Microsoft.Extensions.Logging;
using RouterMonitor.Core;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.Services;

/// <summary>Current internet throughput of one device, in bits per second.</summary>
public sealed record DeviceUsage(double DownloadBps, double UploadBps);

/// <summary>
/// Measures each device's current internet throughput from the router's connection table: every
/// <see cref="Interval"/> it reads all flows with their byte counters and divides each LAN IP's byte
/// growth since the previous read by the elapsed time.
///
/// Reading the table costs a few panel pages, so it only runs while someone is looking: the desktop
/// window is open (<see cref="WindowVisible"/>) or the phone view asked recently (<see cref="Touch"/>).
/// After an idle gap the first read is only a baseline, so the first rate isn't averaged over the gap.
///
/// Known limits: only internet traffic is counted (LAN-to-LAN traffic never enters this table), and
/// the last bytes of a flow that closes between two reads are lost, so values lean slightly low.
/// </summary>
public sealed class TrafficUsageService : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WebDemandWindow = TimeSpan.FromSeconds(30);
    /// <summary>A flow not seen for this long is forgotten (it closed).</summary>
    private static readonly TimeSpan FlowRetention = TimeSpan.FromMinutes(3);

    private readonly IRouterProvider _provider;
    private readonly ILogger<TrafficUsageService> _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private readonly Dictionary<string, (long Tx, long Rx, DateTimeOffset Seen)> _flows = new();
    private DateTimeOffset? _lastSample;
    private long _webDemandUntilTicks;
    private volatile bool _windowVisible;

    private readonly object _lock = new();
    private IReadOnlyDictionary<string, DeviceUsage> _current = new Dictionary<string, DeviceUsage>();
    private DateTimeOffset? _updatedAt;
    private string? _error;

    /// <summary>Raised after every successful measurement (on a background thread).</summary>
    public event Action<IReadOnlyDictionary<string, DeviceUsage>>? Updated;

    public TrafficUsageService(IRouterProvider provider, ILogger<TrafficUsageService> logger)
    {
        _provider = provider;
        _logger = logger;
        _loop = RunAsync(_cts.Token);
    }

    public bool WindowVisible
    {
        get => _windowVisible;
        set => _windowVisible = value;
    }

    /// <summary>Keeps measuring for a while - the phone view calls this on each refresh.</summary>
    public void Touch() => Interlocked.Exchange(ref _webDemandUntilTicks, (DateTimeOffset.UtcNow + WebDemandWindow).UtcTicks);

    private bool IsWanted => _windowVisible || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _webDemandUntilTicks);

    /// <summary>Latest rates by LAN IP; empty until two reads have been taken.</summary>
    public IReadOnlyDictionary<string, DeviceUsage> Current { get { lock (_lock) return _current; } }

    /// <summary>When <see cref="Current"/> was measured; null while there's no fresh value (idle or still taking the baseline).</summary>
    public DateTimeOffset? UpdatedAt { get { lock (_lock) return _updatedAt; } }

    public string? Error { get { lock (_lock) return _error; } }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!IsWanted)
                {
                    GoIdle();
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }

                var started = DateTimeOffset.UtcNow;
                await SampleAsync(ct);

                var wait = Interval - (DateTimeOffset.UtcNow - started);
                // Wake early if demand disappears meanwhile, by waiting in 1 s steps.
                while (wait > TimeSpan.Zero && IsWanted)
                {
                    var step = wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1);
                    await Task.Delay(step, ct);
                    wait -= step;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void GoIdle()
    {
        if (_lastSample is null)
            return;

        _flows.Clear();
        _lastSample = null;
        lock (_lock)
        {
            _current = new Dictionary<string, DeviceUsage>();
            _updatedAt = null;
        }
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        IReadOnlyList<ConnectionCounter> flows;
        try
        {
            flows = await _provider.GetConnectionCountersAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nie udało się odczytać tabeli połączeń routera (zużycie na urządzenie).");
            lock (_lock) _error = ex.Message;
            // A failed read breaks the chain - restart from a fresh baseline.
            _flows.Clear();
            _lastSample = null;
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var isBaseline = _lastSample is null;
        var elapsed = isBaseline ? 0 : (now - _lastSample!.Value).TotalSeconds;

        var bytes = new Dictionary<string, (long Up, long Down)>();
        foreach (var flow in flows)
        {
            long up, down;
            if (_flows.TryGetValue(flow.Key, out var prev))
            {
                // Counters only grow; a drop means the router reused the 5-tuple for a new flow.
                up = flow.TxBytes >= prev.Tx ? flow.TxBytes - prev.Tx : flow.TxBytes;
                down = flow.RxBytes >= prev.Rx ? flow.RxBytes - prev.Rx : flow.RxBytes;
            }
            else
            {
                // Opened since the last read, so all its bytes fall inside this interval.
                up = flow.TxBytes;
                down = flow.RxBytes;
            }

            _flows[flow.Key] = (flow.TxBytes, flow.RxBytes, now);
            bytes.TryGetValue(flow.LanIp, out var sum);
            bytes[flow.LanIp] = (sum.Up + up, sum.Down + down);
        }

        foreach (var stale in _flows.Where(f => now - f.Value.Seen > FlowRetention).Select(f => f.Key).ToList())
            _flows.Remove(stale);

        _lastSample = now;
        if (isBaseline || elapsed <= 0)
        {
            lock (_lock) _error = null;
            return;
        }

        var rates = bytes.ToDictionary(
            kv => kv.Key,
            kv => new DeviceUsage(kv.Value.Down * 8 / elapsed, kv.Value.Up * 8 / elapsed));

        lock (_lock)
        {
            _current = rates;
            _updatedAt = now;
            _error = null;
        }
        Updated?.Invoke(rates);
    }

    /// <summary>
    /// Usage for a device by the IP the router's device list shows - which carries a suffix such as
    /// "192.168.1.2 (Static)" / "(DHCP)", so only the leading address is matched. A device with no
    /// flows right now reads as idle (0/0); null when <paramref name="usage"/> is null or the IP is unknown.
    /// </summary>
    public static DeviceUsage? Lookup(IReadOnlyDictionary<string, DeviceUsage>? usage, string? deviceIp)
    {
        if (usage is null || string.IsNullOrWhiteSpace(deviceIp))
            return null;

        var ip = deviceIp.Trim().Split(' ', '(')[0];
        return usage.TryGetValue(ip, out var found) ? found : new DeviceUsage(0, 0);
    }

    /// <summary>"12,3 Mb/s", "850 kb/s", "0" for idle.</summary>
    public static string Format(double bps) => bps switch
    {
        < 1_000 => "0",
        < 1_000_000 => $"{bps / 1_000:0} kb/s",
        < 10_000_000 => $"{bps / 1_000_000:0.0} Mb/s",
        _ => $"{bps / 1_000_000:0} Mb/s",
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
    }
}
