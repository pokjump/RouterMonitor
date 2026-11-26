namespace RouterMonitor.Core.Models;

/// <summary>
/// One Wi-Fi network (band) of the router as its edit page shows it. <see cref="Id"/> is the panel's
/// interface number (the <c>if=</c> parameter), <see cref="Band"/> e.g. "2.4GHz" / "5GHz".
/// </summary>
public sealed record WifiRadio(int Id, string Title, string Band, string? Ssid, bool Enabled);
