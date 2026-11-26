namespace RouterMonitor.Core.Models;

/// <summary>
/// One row of the router's connection table (NAT/conntrack): a single flow between a LAN device and
/// the internet, with the bytes it has carried so far. <see cref="TxBytes"/> is what the LAN device
/// sent (upload), <see cref="RxBytes"/> what it received (download). Diffing two snapshots per
/// <see cref="Key"/> gives each device's current throughput.
/// </summary>
public sealed record ConnectionCounter(
    string Protocol,
    string LanEndpoint,
    string RemoteEndpoint,
    string LanIp,
    long TxBytes,
    long RxBytes)
{
    /// <summary>Identifies the flow across snapshots.</summary>
    public string Key => $"{Protocol}|{LanEndpoint}|{RemoteEndpoint}";
}
