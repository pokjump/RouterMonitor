using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Core.Providers.AdbVV5822;

/// <summary>
/// Blocking a device's internet access, built from the same QoS pieces as the speed limits: one
/// policer per direction that drops everything (green, yellow and red traffic), plus a classification
/// rule that sends the device's internet traffic through it:
/// <list type="bullet">
/// <item>download: egress to the LAN bridge, destination = device, source NOT the LAN;</item>
/// <item>upload: ingress from the LAN bridge, source = device, destination NOT the LAN.</item>
/// </list>
/// Excluding the LAN keeps DHCP, DNS and the panel working for the device (and the home network
/// itself), so only the internet is cut. The router applies the first matching rule, so block rules
/// are moved to the very top of the classification list - above the device's own limit, the shared
/// priority rule and the ISP's rules. Entries are named <c>RM-block-&lt;mac hex&gt;-dl|ul</c>.
/// (The panel's own parental control needs a separate admin PIN, so it isn't used.)
/// </summary>
public sealed partial class AdbVV5822Provider
{
    [GeneratedRegex("^RM-block-([0-9a-f]{12})-(dl|ul)$")]
    private static partial Regex BlockNameRegex();

    /// <summary>The rate is irrelevant (everything is dropped), but the policer form requires one.</summary>
    private const int BlockPolicerKbps = 64;

    public async Task<IReadOnlyList<DeviceBlock>> GetBlockedDevicesAsync(CancellationToken cancellationToken = default)
    {
        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            return await ReadBlocksAsync(cancellationToken);
        }
        finally
        {
            _qosLock.Release();
        }
    }

    public async Task BlockDeviceAsync(string mac, string ipAddress, CancellationToken cancellationToken = default)
    {
        var macHex = NormalizeMac(mac);
        var ip = CleanIp(ipAddress);

        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            _logger.LogWarning("Blokowanie internetu dla {Mac} ({Ip}).", mac, ip);

            var lan = LanSubnet(ip);
            var dlName = BlockName(macHex, Direction.Download);
            var dlPolicer = await EnsurePolicerAsync(dlName, BlockPolicerKbps, cancellationToken, dropAll: true);
            await EnsureClassAsync(dlName,
                [new IpCriterion("dest_ipv4addr", ip, "255.255.255.255", Exclude: false),
                 new IpCriterion("source_ipv4addr", lan, "255.255.255.0", Exclude: true)],
                "Egress", LanBridgeInterface, dlPolicer, cancellationToken);

            var ulName = BlockName(macHex, Direction.Upload);
            var ulPolicer = await EnsurePolicerAsync(ulName, BlockPolicerKbps, cancellationToken, dropAll: true);
            await EnsureClassAsync(ulName,
                [new IpCriterion("source_ipv4addr", ip, "255.255.255.255", Exclude: false),
                 new IpCriterion("dest_ipv4addr", lan, "255.255.255.0", Exclude: true)],
                "Ingress", LanBridgeInterface, ulPolicer, cancellationToken);

            await KeepBlockClassesFirstAsync(cancellationToken);

            var actual = (await ReadBlocksAsync(cancellationToken)).FirstOrDefault(b => NormalizeMac(b.Mac) == macHex);
            if (actual?.IpAddress != ip)
                throw new InvalidOperationException($"Router nie zapisał blokady zgodnie z żądaniem (odczytano IP {actual?.IpAddress ?? "brak"}).");
        }
        finally
        {
            _qosLock.Release();
        }
    }

    public async Task UnblockDeviceAsync(string mac, CancellationToken cancellationToken = default)
    {
        var macHex = NormalizeMac(mac);

        await _qosLock.WaitAsync(cancellationToken);
        try
        {
            await EnterAdvancedModeAsync(cancellationToken);
            _logger.LogWarning("Odblokowywanie internetu dla {Mac}.", mac);

            bool Own(string name)
            {
                var match = BlockNameRegex().Match(name);
                return match.Success && match.Groups[1].Value == macHex;
            }

            // The class references the policer, so it goes first.
            var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));
            foreach (var cls in classes.Where(c => Own(c.Name)).OrderByDescending(c => c.Instance))
                await GetQosHtmlAsync($"{QosBase}/classes?action=delcls&instance={cls.Instance}", cancellationToken);

            var policers = QosPageParser.ParsePolicers(await GetQosHtmlAsync($"{QosBase}/policers", cancellationToken));
            foreach (var policer in policers.Where(p => Own(p.Name)).OrderByDescending(p => p.Instance))
                await GetQosHtmlAsync($"{QosBase}/policers?action=delqospolicer&instance={policer.Instance}", cancellationToken);

            if ((await ReadBlocksAsync(cancellationToken)).Any(b => NormalizeMac(b.Mac) == macHex))
                throw new InvalidOperationException("Router nadal ma regułę blokady tego urządzenia.");
        }
        finally
        {
            _qosLock.Release();
        }
    }

    private async Task<IReadOnlyList<DeviceBlock>> ReadBlocksAsync(CancellationToken cancellationToken)
    {
        var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));
        var byMac = new Dictionary<string, string?>();
        foreach (var cls in classes)
        {
            var match = BlockNameRegex().Match(cls.Name);
            if (!match.Success)
                continue;

            // The device's own address is the rule's /32 criterion (the LAN /24 is the excluded one).
            var ip = cls.Criteria.Values
                .Select(v => v.Split('/', ' '))
                .Where(parts => parts.Length >= 2 && parts[1].Trim() == "255.255.255.255")
                .Select(parts => parts[0].Trim())
                .FirstOrDefault();
            byMac[match.Groups[1].Value] = byMac.GetValueOrDefault(match.Groups[1].Value) ?? ip;
        }

        return byMac.Select(kv => new DeviceBlock(FormatMac(kv.Key), kv.Value)).ToList();
    }

    /// <summary>Moves the block rules above every other rule (first match wins).</summary>
    private async Task KeepBlockClassesFirstAsync(CancellationToken cancellationToken)
    {
        for (var step = 0; step < 200; step++)
        {
            var classes = QosPageParser.ParseClasses(await GetQosHtmlAsync($"{QosBase}/classes", cancellationToken));
            var firstOther = classes.Select((c, i) => (c, i)).FirstOrDefault(x => !BlockNameRegex().IsMatch(x.c.Name));
            if (firstOther.c is null)
                return;

            var misplaced = classes.Skip(firstOther.i + 1).FirstOrDefault(c => BlockNameRegex().IsMatch(c.Name));
            if (misplaced is null)
                return;

            await GetQosHtmlAsync($"{QosBase}/classes?action=moveup&instance={misplaced.Instance}", cancellationToken);
        }

        _logger.LogWarning("Nie udało się przesunąć reguł blokady na początek listy klasyfikacji.");
    }

    private static string BlockName(string macHex, Direction direction) =>
        $"RM-block-{macHex}-{(direction == Direction.Download ? "dl" : "ul")}";
}
