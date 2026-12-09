using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;

internal static class PipelineAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string SecretTitle = "Secret.Release.Title.S01";
    private const string SecretDetail = "qBittorrent is reporting missing files /mnt/private/path";

    internal static async Task Run(IApplicationPaths paths, ITaskManager tasks)
    {
        Conditions();
        Throttling();
        Digest();
        await DigestDelivery(paths, tasks);
        Console.WriteLine("Media alerts (credentials, outage grace, indexer backoff, stuck downloads), 12 h throttling, digest lines and due-only reads passed.");
    }

    private static void Conditions()
    {
        Check(PipelineAlerts.Conditions(null, null, Now).Length == 0
            && PipelineAlerts.Conditions(new(false, true, null, []), Pipeline(), Now).Select(n => n.Key).SequenceEqual(["media-downloads"]),
            "Without Media Management only the pipeline (when given) may raise conditions.");

        var media = Polling(
            Service("sonarr", Observation(IntegrationId.Sonarr, AccessStatus.AuthenticationFailed)),
            Service("radarr", Observation(IntegrationId.Radarr), firstFailure: Now.AddMinutes(-10)),
            Service("bazarr", Observation(IntegrationId.Bazarr), firstFailure: Now.AddMinutes(-31)),
            Service("prowlarr", Observation(IntegrationId.Prowlarr), lastUsable: Observation(IntegrationId.Prowlarr, backoff: 2, at: Now.AddMinutes(-5))));
        var notices = PipelineAlerts.Conditions(media, Pipeline(), Now);
        Check(notices.Select(n => n.Key).SequenceEqual(["media-down:bazarr", "media-access:sonarr", "media-indexers", "media-downloads"]),
            "Expected credentials, outage-after-grace, indexer and stuck-download conditions only: " + string.Join(",", notices.Select(n => n.Key)));
        var text = string.Join("\n", notices.Select(n => n.Text));
        Check(text.Contains("Sonarr rejected the saved Media Management credentials")
            && text.Contains("Bazarr has not returned usable data since Dec 20 11:29 UTC")
            && text.Contains("2 Prowlarr indexer(s) are temporarily disabled")
            && text.Contains("2 download(s) have had problems for more than a day (1 files missing in qBittorrent, 1 import needs attention)"),
            "Condition text is wrong: " + text);
        Check(!text.Contains(SecretTitle) && !text.Contains("/mnt/private"), "Discord alert text must not carry titles or Arr status text.");

        var partial = Polling(Service("radarr", Observation(IntegrationId.Radarr, compatibility: Compatibility.Partial), firstFailure: Now.AddMinutes(-40)));
        var partialNotice = PipelineAlerts.Conditions(partial, null, Now).Single();
        Check(partialNotice.Key == "media-partial:radarr" && partialNotice.Text.StartsWith("Radarr has been only partly readable since Dec 20 11:20 UTC"),
            "A reachable but partly readable service must not be reported as down: " + partialNotice.Text);
        Check(PipelineAlerts.DigestLines(partial, null, Now)[0] == "Media services: Radarr partly readable since Dec 20 11:20 UTC",
            "Digest must distinguish partly readable services.");

        var stale = Polling(Service("prowlarr", Observation(IntegrationId.Prowlarr),
            lastUsable: Observation(IntegrationId.Prowlarr, backoff: 3, at: Now.AddHours(-3))));
        Check(PipelineAlerts.Conditions(stale, null, Now).Length == 0, "Indexer backoff from an old observation must not alert.");
    }

    private static void Throttling()
    {
        var legacy = new DeskState.Diagnostics([], [], null, null);
        HealthAlerts.Notice[] media = [new("media-downloads", "2 stuck"), new("media-access:sonarr", "rejected")];
        var (first, sent) = HealthAlerts.Evaluate(legacy, Now, false, 0, false, [], [], media);
        Check(sent.Length == 2, "New media conditions must be sent.");
        var acknowledged = HealthAlerts.Acknowledge(first, sent, Now);
        var (_, repeat) = HealthAlerts.Evaluate(legacy with { Health = acknowledged }, Now.AddHours(11), false, 0, false, [], [],
            [.. media, new("media-indexers", "backoff")]);
        Check(repeat.Select(n => n.Key).SequenceEqual(["media-indexers"]), "Media conditions must repeat at most every 12 hours per key.");
        var (_, due) = HealthAlerts.Evaluate(legacy with { Health = acknowledged }, Now.AddHours(12), false, 0, false, [], [], media);
        Check(due.Length == 2, "Media conditions must be eligible again after 12 hours.");
        Check(HealthAlerts.Evaluate(legacy, Now, false, 0, false, [], []).Notices.Length == 0, "Existing callers keep their behaviour.");
    }

    private static void Digest()
    {
        Check(PipelineAlerts.DigestLines(null, Pipeline(), Now).Length == 0, "No Media section without Media Management.");
        var media = Polling(
            Service("radarr", Observation(IntegrationId.Radarr, compatibility: Compatibility.Tested)),
            Service("sonarr", Observation(IntegrationId.Sonarr, AccessStatus.AuthenticationFailed)),
            Service("prowlarr", Observation(IntegrationId.Prowlarr, health: ServiceHealth.Degraded)),
            Service("bazarr", Observation(IntegrationId.Bazarr), firstFailure: Now.AddHours(-2)));
        var lines = PipelineAlerts.DigestLines(media, Pipeline(truncated: true), Now);
        var body = string.Join("\n", lines);
        Check(lines[0] == "Media services: Bazarr unavailable since Dec 20 10:00 UTC · Prowlarr OK, reports health warnings · Radarr OK (tested version) · Sonarr credentials rejected",
            "Service line is wrong: " + lines[0]);
        Check(lines[1] == "Downloads: 5 in queue · 3 with problems (oldest 40 days) · 1 need attention."
            && body.Contains("• 2 files missing in qBittorrent, 1 import needs attention")
            && body.Contains("• Radarr queue unavailable.") && body.Contains("• Sonarr queue truncated at 2000 of 2400 rows."),
            "Download lines are wrong: " + body);
        Check(!body.Contains(SecretTitle) && !body.Contains("/mnt/private"), "Digest must not carry titles or Arr status text.");
        Check(PipelineAlerts.DigestLines(media, null, Now)[^1] == "Downloads: not checked.", "A missing pipeline must be explicit.");

        var formatted = HealthDigest.Format(Now, null, [], [], [], lines);
        Check(formatted.IndexOf("Media services:", StringComparison.Ordinal) < formatted.IndexOf("Tasks:", StringComparison.Ordinal),
            "The Media section belongs before task results.");
    }

    private static async Task DigestDelivery(IApplicationPaths paths, ITaskManager tasks)
    {
        var variable = DeskDiscord.DiagnosticsVariable;
        var saved = Environment.GetEnvironmentVariable(variable);
        var reads = 0;
        var bodies = new List<string>();
        Task<string[]> Media(CancellationToken _)
        {
            reads++;
            return Task.FromResult(new[] { "Media services: Sonarr OK" });
        }
        Task<string> Send(string? _, string content, CancellationToken __)
        {
            bodies.Add(content);
            return Task.FromResult(DeskDiscord.Delivered);
        }
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            await ScheduledHealthDigest.DeliverAsync(paths, tasks, Now, Send, CancellationToken.None, Media);
            Check(reads == 0 && bodies.Count == 0, "Without a webhook the Arr services must not be read.");
            Environment.SetEnvironmentVariable(variable, "https://discord.com/api/webhooks/123/fixture_test_token");
            await ScheduledHealthDigest.DeliverAsync(paths, tasks, Now, Send, CancellationToken.None, Media);
            Check(reads == 1 && bodies.Count == 1 && bodies[0].Contains("Media services: Sonarr OK"), "A due digest must include the Media section.");
            await ScheduledHealthDigest.DeliverAsync(paths, tasks, Now.AddHours(2), Send, CancellationToken.None, Media);
            Check(reads == 1 && bodies.Count == 1, "After today's digest was sent the Arr services must not be read again.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }

    private static PipelineView Pipeline(bool truncated = false)
    {
        PipelineDownload Download(string key, PipelineStage stage, PipelineSeverity severity, double ageDays) =>
            new(key == "s1" ? "sonarr" : "radarr", key, SecretTitle, 3, stage, severity, Now.AddDays(-ageDays), 10, 5, SecretDetail, null);
        return new(Now,
            truncated ? [new("sonarr", "read", 2000, 2400, true, null), new("radarr", "unavailable", 0, 0, false, "network-unavailable")]
                : [new("sonarr", "read", 5, 5, false, null)],
            new Dictionary<string, int>(), new Dictionary<string, int>(),
            [
                Download("s1", PipelineStage.MissingFiles, PipelineSeverity.Problem, 40),
                Download("r1", PipelineStage.ImportBlocked, PipelineSeverity.Problem, 2),
                Download("r2", PipelineStage.MissingFiles, PipelineSeverity.Problem, 0.1),
                Download("r3", PipelineStage.Stalled, PipelineSeverity.Attention, 9),
                Download("r4", PipelineStage.Downloading, PipelineSeverity.Info, 9)
            ]);
    }

    private static MediaPolling.PollingView Polling(params MediaPolling.ServiceView[] services) => new(true, true, true, services);

    private static MediaPolling.ServiceView Service(string id, IntegrationObservation latest, DateTimeOffset? firstFailure = null,
        IntegrationObservation? lastUsable = null) =>
        new(id, "observed", false, latest, lastUsable ?? latest, firstFailure, null);

    private static IntegrationObservation Observation(IntegrationId id, AccessStatus access = AccessStatus.Authenticated,
        Compatibility compatibility = Compatibility.ApparentlyCompatible, ServiceHealth health = ServiceHealth.Healthy,
        int? backoff = null, DateTimeOffset? at = null) =>
        new(id, at ?? Now, Connectivity.Reachable, access, compatibility, health, "1.0.0", "v1",
            backoff is { } count ? [new("indexerStatus", CapabilityStatus.Available, [new("indexersInBackoff", count)])] : []);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
