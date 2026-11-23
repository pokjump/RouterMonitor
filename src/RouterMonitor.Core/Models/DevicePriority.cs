namespace RouterMonitor.Core.Models;

/// <summary>
/// The device that has priority (e.g. a console for cloud gaming): every other device together is
/// held to <see cref="OthersDownloadKbps"/>/<see cref="OthersUploadKbps"/>, so the rest of the line
/// stays free for it. <see cref="IpAddress"/> is the address the router's rules exclude.
/// </summary>
public sealed record DevicePriority(string Mac, string? IpAddress, int? OthersDownloadKbps, int? OthersUploadKbps);
