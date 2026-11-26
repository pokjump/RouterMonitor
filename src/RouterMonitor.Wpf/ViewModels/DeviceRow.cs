using CommunityToolkit.Mvvm.ComponentModel;
using RouterMonitor.Core.Models;
using RouterMonitor.Wpf.Services;

namespace RouterMonitor.Wpf.ViewModels;

/// <summary>An online device in the dashboard list, plus its live throughput (updated more often than the device list).</summary>
public partial class DeviceRow(NetworkDevice device) : ObservableObject
{
    public NetworkDevice Device { get; } = device;

    public string Name => Device.Name;
    public string? IpAddress => Device.IpAddress;
    public string? MacAddress => Device.MacAddress;
    public string? ConnectionType => Device.ConnectionType;

    [ObservableProperty] private string downloadText = "–";
    [ObservableProperty] private string uploadText = "–";
    /// <summary>True while the device moves at least ~100 kb/s in either direction (highlights the row's speeds).</summary>
    [ObservableProperty] private bool isActive;

    public void ApplyUsage(IReadOnlyDictionary<string, DeviceUsage>? usage)
    {
        var u = TrafficUsageService.Lookup(usage, IpAddress);
        if (u is null)
        {
            DownloadText = UploadText = "–";
            IsActive = false;
            return;
        }

        DownloadText = TrafficUsageService.Format(u.DownloadBps);
        UploadText = TrafficUsageService.Format(u.UploadBps);
        IsActive = u.DownloadBps >= 100_000 || u.UploadBps >= 100_000;
    }
}
