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
    internal static readonly TimeSpan IndexerFreshness = TimeSpan.FromHours(2);
    private const int MaximumBaselineKeys = 5000;
    private static readonly long Threshold = Adapters.ProwlarrAdapter.SlowIndexerMs / 1000;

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

    // `known`: downloads ("service:key") acknowledged by the alert baseline; they never raise media-downloads.
    internal static HealthAlerts.Notice[] Conditions(MediaPolling.PollingView? media, PipelineView? pipeline, DateTimeOffset now,
        IReadOnlySet<string>? known = null)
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
            if (backoff is > 0 && now - prowlarr!.ObservedAt < IndexerFreshness)
                notices.Add(new("media-indexers", FormattableString.Invariant(
                    $"{backoff:0} Prowlarr indexer(s) are temporarily disabled after failures. Check Prowlarr indexers.")));
            if (SlowIndexers(prowlarr, now) is (long slow and > 0, var slowest))
                notices.Add(new("media-slow-indexers", FormattableString.Invariant(
                    $"{slow:0} Prowlarr indexer(s) averaged {Threshold} s or more per query over the last day (slowest {slowest / 1000.0:0.#} s). Check Prowlarr indexers.")));
        }

        if (pipeline is not null)
        {
            var stuck = Stuck(pipeline, now).Where(download => known is null || !known.Contains(Identity(download))).ToArray();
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

    internal static string Identity(PipelineDownload download) => download.Service + ":" + download.Key;

    // Fresh (< 2 h) Prowlarr statistics: (indexers at/above the threshold, slowest mean in ms), else (null, 0).
    private static (long? Count, long Slowest) SlowIndexers(IntegrationObservation? prowlarr, DateTimeOffset now)
    {
        if (prowlarr is null || now - prowlarr.ObservedAt >= IndexerFreshness) return (null, 0);
        var metrics = prowlarr.Capabilities.FirstOrDefault(capability => capability.Key == "statistics")?.Metrics;
        var count = metrics?.FirstOrDefault(metric => metric.Name == "indexersSlowerThanThreshold24h")?.Value;
        var slowest = metrics?.FirstOrDefault(metric => metric.Name == "slowestIndexerMeanResponseMs24h")?.Value;
        return count is null || slowest is null ? (null, 0) : ((long)count.Value, (long)slowest.Value);
    }

    // ---- Alert state: first-enable baseline (Q6) and recovery notices (Q7) ----

    // Active: media condition keys that were delivered and have not been announced as recovered.
    // BaselineServices/BaselineKeys: downloads that already had problems when alerting first covered a service.
    internal sealed record Tracking(string[] Active, string[] BaselineServices, string[] BaselineKeys, DateTimeOffset? BaselineAt);

    internal static readonly Tracking Empty = new([], [], [], null);

    internal sealed record Assessment(HealthAlerts.Notice[] Conditions, HealthAlerts.Notice[] Recoveries, Tracking Next);

    internal const string RecoveredPrefix = "recovered:";

    internal static Assessment Assess(Tracking? previous, MediaPolling.PollingView? media, PipelineView? pipeline, DateTimeOffset now)
    {
        // Media Management off, or alerts off (no webhook, so nothing was read): forget everything, so that
        // turning alerts on again starts from a fresh baseline instead of alerting on the existing backlog.
        if (media is not { Enabled: true }) return new(Conditions(media, pipeline, now), [], Empty);

        var prior = previous ?? Empty;
        var services = new HashSet<string>(prior.BaselineServices, StringComparer.Ordinal);
        var keys = new HashSet<string>(prior.BaselineKeys, StringComparer.Ordinal);
        foreach (var source in pipeline?.Sources.Where(source => source.Status == "read") ?? [])
        {
            var downloads = pipeline!.Downloads.Where(download => download.Service == source.Service).ToArray();
            if (services.Add(source.Service))
            {
                foreach (var download in downloads.Where(download => download.Severity == PipelineSeverity.Problem))
                    keys.Add(Identity(download));
            }
            else if (!source.Truncated)
            {
                // A complete read shows which acknowledged downloads are gone or no longer have problems. If one
                // fails again later it is a new problem and may alert.
                var stillProblems = downloads.Where(download => download.Severity == PipelineSeverity.Problem)
                    .Select(Identity).ToHashSet(StringComparer.Ordinal);
                keys.RemoveWhere(key => key.StartsWith(source.Service + ":", StringComparison.Ordinal) && !stillProblems.Contains(key));
            }
        }

        var conditions = Conditions(media, pipeline, now, keys);
        var raised = conditions.Select(notice => notice.Key).ToHashSet(StringComparer.Ordinal);
        var active = new List<string>();
        var recoveries = new List<HealthAlerts.Notice>();
        foreach (var key in prior.Active.Distinct(StringComparer.Ordinal))
        {
            if (raised.Contains(key))
            {
                active.Add(key);
                continue;
            }
            switch (Recovery(key, media, pipeline, now))
            {
                case { } text:
                    active.Add(key); // removed once the recovery notice is delivered
                    recoveries.Add(new(RecoveredPrefix + key, text));
                    break;
                case null when Forgotten(key, media):
                    break;
                default:
                    active.Add(key); // not enough evidence yet that it cleared
                    break;
            }
        }

        var next = new Tracking(active.ToArray(), services.Order(StringComparer.Ordinal).ToArray(),
            keys.Order(StringComparer.Ordinal).Take(MaximumBaselineKeys).ToArray(),
            prior.BaselineAt ?? (services.Count > 0 ? now : null));
        return new(conditions, recoveries.ToArray(), next);
    }

    // After a successful Discord delivery: delivered media conditions become active, delivered recoveries
    // close theirs and clear the 12-hour repeat timer so a new failure is reported straight away.
    internal static HealthAlerts.State Acknowledge(HealthAlerts.State health, Tracking next, HealthAlerts.Notice[] delivered)
    {
        var active = new HashSet<string>(next.Active, StringComparer.Ordinal);
        var lastSent = new Dictionary<string, DateTimeOffset>(health.LastSent, StringComparer.Ordinal);
        foreach (var notice in delivered)
        {
            if (notice.Key.StartsWith(RecoveredPrefix, StringComparison.Ordinal))
            {
                var key = notice.Key[RecoveredPrefix.Length..];
                active.Remove(key);
                lastSent.Remove(key);
                lastSent.Remove(notice.Key);
            }
            else if (notice.Key.StartsWith("media-", StringComparison.Ordinal)) active.Add(notice.Key);
        }
        return health with { LastSent = lastSent, Media = next with { Active = active.Order(StringComparer.Ordinal).ToArray() } };
    }

    // Text when there is positive evidence that the condition cleared; null when unknown or still failing.
    private static string? Recovery(string key, MediaPolling.PollingView media, PipelineView? pipeline, DateTimeOffset now)
    {
        var (kind, id) = key.IndexOf(':') is var colon and > 0 ? (key[..colon], key[(colon + 1)..]) : (key, "");
        switch (kind)
        {
            case "media-access" or "media-down" or "media-partial":
                var service = media.Services.FirstOrDefault(candidate => candidate.Id == id);
                if (service?.Latest is not { Access: AccessStatus.Authenticated, Connectivity: Connectivity.Reachable } || service.FirstFailureAt is not null)
                    return null;
                var name = Names.GetValueOrDefault(id, id);
                return kind == "media-access" ? $"{name} accepts the saved credentials again." : $"{name} is returning usable data again.";
            case "media-indexers":
                var prowlarr = media.Services.FirstOrDefault(candidate => candidate.Id == "prowlarr")?.LastUsable;
                var backoff = prowlarr?.Capabilities.FirstOrDefault(capability => capability.Key == "indexerStatus")?
                    .Metrics.FirstOrDefault(metric => metric.Name == "indexersInBackoff")?.Value;
                return backoff == 0 && now - prowlarr!.ObservedAt < IndexerFreshness ? "No Prowlarr indexers are disabled any more." : null;
            case "media-slow-indexers":
                var stats = media.Services.FirstOrDefault(candidate => candidate.Id == "prowlarr")?.LastUsable;
                return SlowIndexers(stats, now) is (0L, _)
                    ? FormattableString.Invariant($"Prowlarr indexers are averaging under {Threshold} s per query again.") : null;
            case "media-downloads":
                return pipeline is not null && pipeline.Sources.Length > 0
                    && pipeline.Sources.All(source => source.Status == "read" && !source.Truncated)
                    ? "Downloads that had problems for more than a day have cleared or been dealt with." : null;
            default:
                return null;
        }
    }

    // A condition whose service was removed from Media Management is dropped without a notice.
    private static bool Forgotten(string key, MediaPolling.PollingView media) =>
        key.IndexOf(':') is var colon and > 0 && key[..colon] is "media-access" or "media-down" or "media-partial"
        && media.Services.All(service => service.Id != key[(colon + 1)..])
        || key is "media-indexers" or "media-slow-indexers" && media.Services.All(service => service.Id != "prowlarr");

    private static string Breakdown(IEnumerable<PipelineDownload> downloads) => string.Join(", ", downloads
        .GroupBy(download => download.Stage).OrderByDescending(group => group.Count()).ThenBy(group => group.Key)
        .Select(group => FormattableString.Invariant($"{group.Count()} {StageWords[group.Key]}")));

    private static string Stamp(DateTimeOffset time) =>
        time.UtcDateTime.ToString("MMM d HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
