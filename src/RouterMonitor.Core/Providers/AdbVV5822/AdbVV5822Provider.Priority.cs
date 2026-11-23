using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Core.Providers.AdbVV5822;

/// <summary>
/// "Priority device" (e.g. a console used for cloud gaming). On a slow line the router cannot make
/// one device's download faster - the queue that matters sits at the ISP, before our router. What it
/// can do is keep everyone else below the line speed, so that queue never fills and the priority
/// device always finds free bandwidth. So this is one shared policer per direction ("all other
/// devices together may use at most X") plus a classification rule matching every LAN device except
/// the priority one:
/// <list type="bullet">
/// <item>download: egress to the LAN bridge, destination NOT the priority IP, source NOT the LAN
/// (so the router's own traffic to the LAN - this app, the panel - isn't counted);</item>
/// <item>upload: ingress from the LAN bridge, source NOT the priority IP, destination NOT the LAN.</item>
/// </list>
/// Entries are named <c>RM-prio-&lt;mac hex&gt;-dl|ul</c>. The rules are kept below the per-device
/// limit rules, so a device with its own limit is held to that limit instead of the shared one.
/// </summary>
public sealed partial class AdbVV5822Provider
{
    [GeneratedRegex("^RM-prio-([0-9a-f]{12})-(dl|ul)$")]
    private static partial Regex PriorityNameRegex();

    public async Task<DevicePriority?> GetPriorityAsync(CancellationToken cancellationToken = default)
    {
        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            return await ReadPriorityAsync(cancellationToken);
        }
        finally
        {
            _qosLock.Release();
        }
    }

    public async Task SetPriorityAsync(string mac, string ipAddress, int othersDownloadKbps, int othersUploadKbps, CancellationToken cancellationToken = default)
    {
        var macHex = NormalizeMac(mac);
        var ip = CleanIp(ipAddress);
        if (othersDownloadKbps <= 0 || othersUploadKbps <= 0)
            throw new ArgumentOutOfRangeException(nameof(othersDownloadKbps), "Limit dla pozostałych urządzeń musi być większy od zera.");

        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            _logger.LogInformation("Priorytet dla {Mac} ({Ip}): pozostałe urządzenia razem max ↓ {Down} kbps, ↑ {Up} kbps.",
                mac, ip, othersDownloadKbps, othersUploadKbps);

            // Only one priority device at a time: drop entries left for a different one.
            await RemovePriorityEntriesAsync(keepMacHex: macHex, cancellationToken);

            var lan = LanSubnet(ip);
            var dlName = PriorityName(macHex, Direction.Download);
            var dlPolicer = await EnsurePolicerAsync(dlName, othersDownloadKbps, cancellationToken);
            await EnsureClassAsync(dlName,
                [new IpCriterion("dest_ipv4addr", ip, "255.255.255.255", Exclude: true),
                 new IpCriterion("source_ipv4addr", lan, "255.255.255.0", Exclude: true)],
                "Egress", LanBridgeInterface, dlPolicer, cancellationToken);

            var ulName = PriorityName(macHex, Direction.Upload);
            var ulPolicer = await EnsurePolicerAsync(ulName, othersUploadKbps, cancellationToken);
            await EnsureClassAsync(ulName,
                [new IpCriterion("source_ipv4addr", ip, "255.255.255.255", Exclude: true),
                 new IpCriterion("dest_ipv4addr", lan, "255.255.255.0", Exclude: true)],
                "Ingress", LanBridgeInterface, ulPolicer, cancellationToken);

            await KeepPriorityClassesLastAsync(cancellationToken);

            var actual = await ReadPriorityAsync(cancellationToken);
            if (actual is null || NormalizeMac(actual.Mac) != macHex || actual.IpAddress != ip
                || actual.OthersDownloadKbps != othersDownloadKbps || actual.OthersUploadKbps != othersUploadKbps)
            {
                throw new InvalidOperationException(
                    $"Router nie zapisał priorytetu zgodnie z żądaniem (odczytano: IP {actual?.IpAddress ?? "brak"}, " +
                    $"pobieranie {actual?.OthersDownloadKbps?.ToString() ?? "brak"}, wysyłanie {actual?.OthersUploadKbps?.ToString() ?? "brak"}).");
            }
        }
        finally
        {
            _qosLock.Release();
        }
    }

    public async Task RemovePriorityAsync(CancellationToken cancellationToken = default)
    {
        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            _logger.LogInformation("Wyłączanie priorytetu urządzenia.");
            await RemovePriorityEntriesAsync(keepMacHex: null, cancellationToken);
        }
        finally
        {
            _qosLock.Release();
        }
    }

    private async Task<DevicePriority?> ReadPriorityAsync(CancellationToken cancellationToken)
    {
        var policers = QosPageParser.ParsePolicers(await GetQosHtmlAsync($"{QosBase}/policers", cancellationToken));
        var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));

        string? macHex = null;
        int? down = null, up = null;
        foreach (var policer in policers)
        {
            var match = PriorityNameRegex().Match(policer.Name);
            if (!match.Success)
                continue;
            macHex = match.Groups[1].Value;
            var cir = QosPageParser.ReadIntInput(
                await GetQosHtmlAsync($"{QosBase}/policers/policersedit?instance={policer.Instance}", cancellationToken), "cir");
            if (match.Groups[2].Value == "dl") down = cir; else up = cir;
        }

        // The excluded priority IP is the /32 criterion of the download rule.
        string? ip = null;
        foreach (var cls in classes)
        {
            var match = PriorityNameRegex().Match(cls.Name);
            if (!match.Success)
                continue;
            macHex ??= match.Groups[1].Value;
            ip ??= cls.Criteria.Values
                .Select(v => v.Split('/', ' '))
                .Where(parts => parts.Length >= 2 && parts[1].Trim() == "255.255.255.255")
                .Select(parts => parts[0].Trim())
                .FirstOrDefault();
        }

        return macHex is null ? null : new DevicePriority(FormatMac(macHex), ip, down, up);
    }

    private async Task RemovePriorityEntriesAsync(string? keepMacHex, CancellationToken cancellationToken)
    {
        bool Stale(string name)
        {
            var match = PriorityNameRegex().Match(name);
            return match.Success && match.Groups[1].Value != keepMacHex;
        }

        var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));
        foreach (var cls in classes.Where(c => Stale(c.Name)).OrderByDescending(c => c.Instance))
            await GetQosHtmlAsync($"{QosBase}/classes?action=delcls&instance={cls.Instance}", cancellationToken);

        var policers = QosPageParser.ParsePolicers(await GetQosHtmlAsync($"{QosBase}/policers", cancellationToken));
        foreach (var policer in policers.Where(p => Stale(p.Name)).OrderByDescending(p => p.Instance))
            await GetQosHtmlAsync($"{QosBase}/policers?action=delqospolicer&instance={policer.Instance}", cancellationToken);
    }

    /// <summary>
    /// The router applies the first matching rule, so the catch-all priority rules have to stay below
    /// every other rule (a device's own limit wins over the shared one; the ISP's rules keep working).
    /// </summary>
    private async Task KeepPriorityClassesLastAsync(CancellationToken cancellationToken)
    {
        for (var step = 0; step < 100; step++)
        {
            var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));
            var lastOther = classes.Select((c, i) => (c, i)).LastOrDefault(x => !PriorityNameRegex().IsMatch(x.c.Name));
            if (lastOther.c is null)
                return;

            var misplaced = classes.Take(lastOther.i).FirstOrDefault(c => PriorityNameRegex().IsMatch(c.Name));
            if (misplaced is null)
                return;

            await GetQosHtmlAsync($"{QosBase}/classes?action=movedown&instance={misplaced.Instance}", cancellationToken);
        }

        _logger.LogWarning("Nie udało się przesunąć reguł priorytetu na koniec listy klasyfikacji.");
    }

    private static string PriorityName(string macHex, Direction direction) =>
        $"RM-prio-{macHex}-{(direction == Direction.Download ? "dl" : "ul")}";

    /// <summary>The home network is a /24 (192.168.1.0/24 on this router).</summary>
    private static string LanSubnet(string ip)
    {
        var parts = ip.Split('.');
        return $"{parts[0]}.{parts[1]}.{parts[2]}.0";
    }
}
