using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using RouterMonitor.Core.Http;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Core.Providers.AdbVV5822;

/// <summary>
/// Turning the Wi-Fi networks on and off via their edit pages (<c>/ui/dboard/wifi?edit=wifi&amp;if=N</c>,
/// e.g. if=1 = 2.4 GHz, if=3 = 5 GHz on firmware 7.6.0.0010). The page is one big form (SSID, password,
/// channel, WPS...); saving resends every field as rendered with only <c>enable</c> changed, so nothing
/// else is touched.
/// </summary>
public sealed partial class AdbVV5822Provider
{
    [GeneratedRegex(@"wifi\?edit=wifi&(?:amp;)?if=(\d+)")]
    private static partial Regex WifiEditLinkRegex();

    [GeneratedRegex(@"<label class=""panel"">\s*Wi-Fi\s*-\s*(.*?)\s*</label>", RegexOptions.Singleline)]
    private static partial Regex WifiTitleRegex();

    [GeneratedRegex(@"\((\d+(?:[.,]\d+)?\s*GHz)\)", RegexOptions.IgnoreCase)]
    private static partial Regex WifiBandRegex();

    /// <summary>The MAC access list is filled in by script, not as inputs: <c>var values = new Array(); ... init(values)</c>.</summary>
    [GeneratedRegex(@"var values = new Array\(\);(.*?)aclMACListFieldList\.init", RegexOptions.Singleline)]
    private static partial Regex AclScriptRegex();

    [GeneratedRegex(@"[0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}")]
    private static partial Regex MacRegex();

    /// <summary>
    /// Interfaces seen on the overview so far. A switched-off band might no longer be linked there, so
    /// remember it to still offer switching it back on.
    /// </summary>
    private readonly SortedSet<int> _knownWifiIds = [];

    public async Task<IReadOnlyList<WifiRadio>> GetWifiRadiosAsync(CancellationToken cancellationToken = default)
    {
        var overview = await GetHtmlEnsureSessionAsync(_options.OverviewPath, cancellationToken);
        lock (_knownWifiIds)
        {
            foreach (Match match in WifiEditLinkRegex().Matches(overview))
                _knownWifiIds.Add(int.Parse(match.Groups[1].Value));
            if (_knownWifiIds.Count == 0)
                _knownWifiIds.UnionWith([1, 3]);
        }

        int[] ids;
        lock (_knownWifiIds)
            ids = _knownWifiIds.ToArray();

        var radios = new List<WifiRadio>();
        foreach (var id in ids)
            radios.Add(ParseWifiPage(id, await GetWifiPageAsync(id, cancellationToken)));
        return radios;
    }

    public async Task SetWifiRadioEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default)
    {
        var html = await GetWifiPageAsync(id, cancellationToken);
        var radio = ParseWifiPage(id, html);
        _logger.LogWarning("{Action} Wi-Fi {Title}.", enabled ? "Włączanie" : "Wyłączanie", radio.Title);
        if (radio.Enabled == enabled)
            return;

        var fields = QosPageParser.ReadFormFields(html);
        if (!fields.Any(f => f.Key == "action__key"))
            throw new InvalidOperationException("Strona Wi-Fi nie zawiera klucza action__key - sesja mogła wygasnąć.");
        if (!fields.Any(f => f.Key == "enable"))
            throw new InvalidOperationException("Na stronie Wi-Fi nie znaleziono przełącznika „Włącz”.");

        fields = fields.Select(f => f.Key == "enable" ? new KeyValuePair<string, string>("enable", enabled ? "true" : "false") : f).ToList();

        // Resend the MAC access list as the browser's script would, so saving never empties it.
        var acl = AclScriptRegex().Match(html);
        if (acl.Success)
            fields.AddRange(MacRegex().Matches(acl.Groups[1].Value).Select(m => new KeyValuePair<string, string>("aclMAC", m.Value)));

        fields.Add(new("apply", "Zastosuj"));

        try
        {
            var result = await _http.PostFormAsync(WifiPagePath(id), fields, cancellationToken, _options.QosTimeout);
            DumpIfEnabled(result, $"wifi-post-{id}");
        }
        catch (RouterCommunicationException ex) when (!enabled)
        {
            // Switching off the band this PC itself is on drops the connection before the answer comes.
            _logger.LogWarning(ex, "Połączenie przerwane podczas wyłączania Wi-Fi {Title} - sprawdzanie stanu.", radio.Title);
        }

        // The radio needs a moment to change state; read back until the page agrees.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            try
            {
                if (ParseWifiPage(id, await GetWifiPageAsync(id, cancellationToken)).Enabled == enabled)
                    return;
            }
            catch (RouterCommunicationException) when (attempt < 4)
            {
            }
        }

        throw new InvalidOperationException($"Router nie zmienił stanu Wi-Fi {radio.Title}.");
    }

    private async Task<string> GetWifiPageAsync(int id, CancellationToken cancellationToken)
    {
        var html = await GetHtmlEnsureSessionAsync(WifiPagePath(id), cancellationToken, _options.QosTimeout);
        DumpIfEnabled(html, $"wifi-{id}");
        if (!WifiTitleRegex().IsMatch(html))
            throw new InvalidOperationException($"Router nie zwrócił strony ustawień Wi-Fi (if={id}).");
        return html;
    }

    private static string WifiPagePath(int id) => $"/ui/dboard/wifi?edit=wifi&if={id}";

    private static WifiRadio ParseWifiPage(int id, string html)
    {
        var title = HtmlEntity.DeEntitize(WifiTitleRegex().Match(html).Groups[1].Value).Trim();
        var bandMatch = WifiBandRegex().Match(title);
        var band = bandMatch.Success ? bandMatch.Groups[1].Value.Replace(" ", "") : title;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var enabled = doc.DocumentNode.SelectSingleNode("//input[@name='enable' and @checked]")?.GetAttributeValue("value", "")
            ?? throw new InvalidOperationException($"Nie udało się odczytać stanu Wi-Fi {title}.");
        var ssid = doc.DocumentNode.SelectSingleNode("//input[@name='ssid']")?.GetAttributeValue("value", "");

        return new WifiRadio(id, title, band, ssid is null ? null : HtmlEntity.DeEntitize(ssid), enabled == "true");
    }
}
