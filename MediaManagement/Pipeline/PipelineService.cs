namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

internal enum PipelineReadOutcome { Completed, Disabled, Busy }

// Builds the download pipeline on demand from the enabled Sonarr/Radarr (and optional qBittorrent)
// connections. The view is kept only in memory and reused for CacheLifetime, so opening the dashboard
// repeatedly does not re-read large queues. No background polling.
internal sealed class PipelineService
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ForcedRefreshSpacing = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(90);
    private static readonly IntegrationId[] QueueServices = [IntegrationId.Sonarr, IntegrationId.Radarr];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly MediaManagementSettings _settings;
    private readonly ArrQueuePipeline _queues;
    private readonly TorrentLookup _torrents;
    private readonly TimeProvider _clock;
    private PipelineView? _cached;
    private string? _cachedConfiguration;

    internal PipelineService(string dataPath, IntegrationHttp http, TimeProvider clock)
    {
        _settings = new(dataPath);
        _queues = new(http);
        _torrents = new(http, clock);
        _clock = clock;
    }

    internal async Task<(PipelineReadOutcome Outcome, PipelineView? View)> Read(bool refresh, CancellationToken cancellationToken)
    {
        var configuration = _settings.ReadPollingConfiguration();
        var queues = QueueServices.Select(id => configuration.Targets.FirstOrDefault(target => target.Id == id))
            .OfType<MediaManagementSettings.PollingTarget>().ToArray();
        if (!configuration.Enabled || queues.Length == 0) return (PipelineReadOutcome.Disabled, null);
        var torrents = configuration.Targets.FirstOrDefault(target => target.Id == IntegrationId.QBittorrent);
        var fingerprint = string.Join("|", queues.Append(torrents).OfType<MediaManagementSettings.PollingTarget>()
            .Select(target => target.Id + ":" + target.Revision));

        if (!await _gate.WaitAsync(0, cancellationToken)) return (PipelineReadOutcome.Busy, _cached);
        try
        {
            var now = _clock.GetUtcNow();
            if (_cached is { } cached && _cachedConfiguration == fingerprint)
            {
                var age = now - cached.GeneratedAt;
                if (age < CacheLifetime && (!refresh || age < ForcedRefreshSpacing)) return (PipelineReadOutcome.Completed, cached);
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ReadBudget);
            var sources = new List<PipelineSource>();
            var downloads = new List<PipelineDownload>();
            foreach (var target in queues)
            {
                var result = await _queues.Read(target.Id, target.Connection, now, budget.Token);
                sources.Add(result.Source);
                downloads.AddRange(result.Downloads);
            }

            if (torrents is not null)
            {
                var hashes = downloads.Select(download => download.Key).Where(key => !key.StartsWith("row:", StringComparison.Ordinal)).ToArray();
                var lookup = await _torrents.Read(torrents.Connection, hashes, budget.Token);
                sources.Add(new("qbittorrent", lookup.DiagnosticCode is null ? "read" : "unavailable", lookup.Torrents.Count,
                    hashes.Distinct(StringComparer.Ordinal).Count(), false, lookup.DiagnosticCode));
                for (var index = 0; index < downloads.Count; index++)
                    if (lookup.Torrents.TryGetValue(downloads[index].Key, out var detail))
                        downloads[index] = downloads[index] with { Torrent = detail };
            }

            var ordered = downloads.OrderByDescending(download => download.Severity)
                .ThenBy(download => download.Added ?? DateTimeOffset.MaxValue).ToArray();
            var view = new PipelineView(now, sources.ToArray(),
                Enum.GetValues<PipelineStage>().ToDictionary(stage => Key(stage.ToString()), stage => ordered.Count(d => d.Stage == stage)),
                Enum.GetValues<PipelineSeverity>().ToDictionary(level => Key(level.ToString()), level => ordered.Count(d => d.Severity == level)),
                ordered);
            _cached = view;
            _cachedConfiguration = fingerprint;
            return (PipelineReadOutcome.Completed, view);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Key(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
