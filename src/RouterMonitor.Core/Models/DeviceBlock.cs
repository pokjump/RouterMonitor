namespace RouterMonitor.Core.Models;

/// <summary>
/// A device whose internet access this app has cut off in the router. <see cref="IpAddress"/> is the
/// address the router's rules match on; <see cref="Mac"/> identifies the device so the rules can be
/// moved when it gets a different IP.
/// </summary>
public sealed record DeviceBlock(string Mac, string? IpAddress);
