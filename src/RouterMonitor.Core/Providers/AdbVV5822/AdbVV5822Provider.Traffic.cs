using RouterMonitor.Core.Models;

namespace RouterMonitor.Core.Providers.AdbVV5822;

public sealed partial class AdbVV5822Provider
{
    private const string ConnectionSummaryPath = "/ui/dboard/diagnostics/consummary";

    /// <summary>Safety cap: at 50 flows per page this is 1000 flows, far above what a home network keeps open.</summary>
    private const int MaxConnectionPages = 20;

    public async Task<IReadOnlyList<ConnectionCounter>> GetConnectionCountersAsync(CancellationToken cancellationToken = default)
    {
        var first = await GetConnectionPageAsync(1, cancellationToken);
        var all = new List<ConnectionCounter>(ConnectionSummaryParser.ParseRows(first));

        var pages = Math.Min(ConnectionSummaryParser.ParsePageCount(first), MaxConnectionPages);
        for (var p = 2; p <= pages; p++)
            all.AddRange(ConnectionSummaryParser.ParseRows(await GetConnectionPageAsync(p, cancellationToken)));

        // Flows shift between pages while they are fetched, so one can show up twice - keep the later copy.
        return all.GroupBy(c => c.Key).Select(g => g.Last()).ToList();
    }

    /// <summary>The page only renders in advanced mode, which a re-login drops - re-enter it and retry once.</summary>
    private async Task<string> GetConnectionPageAsync(int page, CancellationToken cancellationToken)
    {
        var path = $"{ConnectionSummaryPath}?p={page}";
        var html = await GetHtmlEnsureSessionAsync(path, cancellationToken);
        if (ConnectionSummaryParser.IsConnectionPage(html))
            return html;

        await EnterAdvancedModeAsync(cancellationToken);
        html = await GetHtmlEnsureSessionAsync(path, cancellationToken);
        if (!ConnectionSummaryParser.IsConnectionPage(html))
        {
            DumpIfEnabled(html, $"consummary-{page}");
            throw new InvalidOperationException("Router nie zwrócił tabeli połączeń (Diagnostyka → Połączenia).");
        }
        return html;
    }
}
