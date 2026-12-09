using System.Globalization;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Turns Media Management observations and the download pipeline into diagnostic alert conditions and
// digest lines. Pure functions: the scheduled tasks own reading, delivery and repeat throttling
// (HealthAlerts' 12-hour interval per key). Discord text carries service names and counts only,
// never release titles, Arr status text, URLs or credentials.
internal static class PipelineAlerts
{
    internal static readonly TimeSpan OutageGrace = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan StuckAfter = TimeSpan.FromHours(24);

    private static readonly Dictionary<string, string> Names = IntegrationRegistry.Definitions
        .ToDictionary(definition => definition.Key, definition => definition.DisplayName, StringComparer.Ordinal);

    private static readonly Dictionary<PipelineStage, string> StageWords = new()
    {
        [PipelineStage.MissingFiles] = "files missing in qBittorrent",
        [PipelineStage.ImportBlocked] = "import needs attention",
        [PipelineStage.Failed] = "failed",
        [PipelineStage.Warning] = "download error",
        [PipelineStage.Stalled] = "stalled",
        [PipelineStage.FetchingMetadata] = "fetching metadata",
        [PipelineStage.Pending] = "waiting",
        [PipelineStage.Downloading] = "downloading",
        [PipelineStage.ImportWaiting] = "importing"
    };

    internal static HealthAlerts.Notice[] Conditions(MediaPolling.PollingView? media, PipelineView? pipeline, DateTimeOffset now)
    {
        var notices = new List<HealthAlerts.Notice>();
        if (media is { Enabled: true })
        {
            foreach (var service in media.Services.OrderBy(service => service.Id, StringComparer.Ordinal))
            {
                var name = Names.GetValueOrDefault(service.Id, service.Id);
                if (service.Latest is { Access: AccessStatus.AuthenticationFailed or AccessStatus.AuthorizationFailed })
                    notices.Add(new("media-access:" + service.Id,
                        $"{name} rejected the saved Media Management credentials. Its checks are paused until the settings change or a manual test succeeds."));
                else if (service.FirstFailureAt is { } since && now - since >= OutageGrace)
                    notices.Add(PartlyReadable(service)
                        ? new("media-partial:" + service.Id, $"{name} has been only partly readable since {Stamp(since)}. Check Media Management.")
                        : new("media-down:" + service.Id, $"{name} has not returned usable data since {Stamp(since)}. Check Media Management."));
            }

            var prowlarr = media.Services.FirstOrDefault(service => service.Id == "prowlarr")?.LastUsable;
            var backoff = prowlarr?.Capabilities.FirstOrDefault(capability => capability.Key == "indexerStatus")?
                .Metrics.FirstOrDefault(metric => metric.Name == "indexersInBackoff")?.Value;
            if (backoff is > 0 && now - prowlarr!.ObservedAt < TimeSpan.FromHours(2))
                notices.Add(new("media-indexers", FormattableString.Invariant(
                    $"{backoff:0} Prowlarr indexer(s) are temporarily disabled after failures. Check Prowlarr indexers.")));
        }

        if (pipeline is not null)
        {
            var stuck = Stuck(pipeline, now);
            if (stuck.Length > 0)
                notices.Add(new("media-downloads", FormattableString.Invariant(
                    $"{stuck.Length} download(s) have had problems for more than a day ({Breakdown(stuck)}). Check Media Management → Downloads.")));
        }
        return notices.ToArray();
    }

    internal static string[] DigestLines(MediaPolling.PollingView? media, PipelineView? pipeline, DateTimeOffset now)
    {
        if (media is not { Enabled: true }) return [];
        var lines = new List<string>();
        lines.Add(media.Services.Length == 0 ? "Media services: none enabled."
            : "Media services: " + string.Join(" · ", media.Services.OrderBy(service => service.Id, StringComparer.Ordinal)
                .Select(service => Names.GetValueOrDefault(service.Id, service.Id) + " " + ServiceState(service, now))));
        if (pipeline is null)
        {
            lines.Add("Downloads: not checked.");
            return lines.ToArray();
        }

        var problems = pipeline.Downloads.Where(download => download.Severity == PipelineSeverity.Problem).ToArray();
        var attention = pipeline.Downloads.Count(download => download.Severity == PipelineSeverity.Attention);
        var oldest = problems.Where(download => download.Added is not null).Select(download => now - download.Added!.Value)
            .DefaultIfEmpty().Max();
        var summary = FormattableString.Invariant($"Downloads: {pipeline.Downloads.Length} in queue · {problems.Length} with problems")
            + (oldest > TimeSpan.Zero ? FormattableString.Invariant($" (oldest {Math.Floor(oldest.TotalDays):0} days)") : "")
            + FormattableString.Invariant($" · {attention} need attention.");
        lines.Add(summary);
        if (problems.Length > 0) lines.Add("• " + Breakdown(problems));
        foreach (var source in pipeline.Sources.Where(source => source.Status != "read"))
            lines.Add("• " + Names.GetValueOrDefault(source.Service, source.Service) + " queue unavailable.");
        foreach (var source in pipeline.Sources.Where(source => source.Truncated))
            lines.Add(FormattableString.Invariant($"• {Names.GetValueOrDefault(source.Service, source.Service)} queue truncated at {source.Rows} of {source.TotalRecords} rows."));
        return lines.ToArray();
    }

    internal static PipelineDownload[] Stuck(PipelineView pipeline, DateTimeOffset now) => pipeline.Downloads
        .Where(download => download.Severity == PipelineSeverity.Problem && download.Added is { } added && now - added >= StuckAfter)
        .ToArray();

    private static string ServiceState(MediaPolling.ServiceView service, DateTimeOffset now)
    {
        var latest = service.Latest;
        if (latest is null) return "waiting for first check";
        if (latest.Access is AccessStatus.AuthenticationFailed or AccessStatus.AuthorizationFailed) return "credentials rejected";
        if (service.FirstFailureAt is { } since) return (PartlyReadable(service) ? "partly readable since " : "unavailable since ") + Stamp(since);
        var compatibility = latest.Compatibility switch
        {
            Compatibility.Tested => "OK (tested version)",
            Compatibility.ApparentlyCompatible => "OK",
            Compatibility.Partial => "partly readable",
            _ => "unknown"
        };
        return latest.Health == ServiceHealth.Degraded ? compatibility + ", reports health warnings" : compatibility;
    }

    // Polling counts a reachable, authenticated but Partial observation as a failure (FirstFailureAt is set),
    // yet some data is still arriving; say so rather than calling the service down.
    private static bool PartlyReadable(MediaPolling.ServiceView service) =>
        service.Latest is { Connectivity: Connectivity.Reachable, Access: AccessStatus.Authenticated, Compatibility: Compatibility.Partial };

    private static string Breakdown(IEnumerable<PipelineDownload> downloads) => string.Join(", ", downloads
        .GroupBy(download => download.Stage).OrderByDescending(group => group.Count()).ThenBy(group => group.Key)
        .Select(group => FormattableString.Invariant($"{group.Count()} {StageWords[group.Key]}")));

    private static string Stamp(DateTimeOffset time) =>
        time.UtcDateTime.ToString("MMM d HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
