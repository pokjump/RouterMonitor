using System.Net;
using System.Text.RegularExpressions;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Core.Providers.AdbVV5822;

/// <summary>
/// Parses Diagnostyka → Połączenia (/ui/dboard/diagnostics/consummary?p=N). Each page is a table of
/// up to 50 flows; columns: #, protocol, LAN ip:port, modem (NAT) ip:port, WAN ip:port, status, TTL,
/// bytes "TX/RX", packets "TX/RX", ALG, WAN device, routing type, direction, flags. Paging links are
/// plain "?p=N" anchors.
/// </summary>
internal static partial class ConnectionSummaryParser
{
    [GeneratedRegex(@"<tr class='formRow'>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<td[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"href='\?p=(\d+)'", RegexOptions.IgnoreCase)]
    private static partial Regex PageLinkRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    /// <summary>True when the HTML is the connection table (the panel shows something else outside advanced mode).</summary>
    public static bool IsConnectionPage(string html) => html.Contains("id='totallines'", StringComparison.OrdinalIgnoreCase);

    /// <summary>Highest page number linked from this page (1 when there is no paging).</summary>
    public static int ParsePageCount(string html)
    {
        var max = 1;
        foreach (Match m in PageLinkRegex().Matches(html))
            if (int.TryParse(m.Groups[1].Value, out var p) && p > max)
                max = p;
        return max;
    }

    public static IReadOnlyList<ConnectionCounter> ParseRows(string html)
    {
        var result = new List<ConnectionCounter>();
        foreach (Match row in RowRegex().Matches(html))
        {
            var cells = CellRegex().Matches(row.Groups[1].Value)
                .Select(c => WebUtility.HtmlDecode(TagRegex().Replace(c.Groups[1].Value, "")).Trim())
                .ToArray();
            if (cells.Length < 9)
                continue;

            var bytes = cells[7].Split('/');
            if (bytes.Length != 2 || !long.TryParse(bytes[0], out var tx) || !long.TryParse(bytes[1], out var rx))
                continue;

            var lan = cells[2];
            var colon = lan.LastIndexOf(':');
            var lanIp = colon > 0 ? lan[..colon] : lan;
            if (!IPAddress.TryParse(lanIp, out _))
                continue;

            result.Add(new ConnectionCounter(cells[1], lan, cells[4], lanIp, tx, rx));
        }
        return result;
    }
}
