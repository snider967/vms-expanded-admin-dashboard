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
        SlowIndexers();
        Baseline();
        Recoveries();
        StateCompatibility();
        Throttling();
        Digest();
        await DigestDelivery(paths, tasks);
        Console.WriteLine("Media alerts (credentials, outage grace, indexer backoff, slow indexers, stuck downloads), first-enable baseline, recovery notices, saved-state compatibility, 12 h throttling, digest lines and due-only reads passed.");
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

    private static void SlowIndexers()
    {
        IntegrationObservation Stats(long slowest, long count, DateTimeOffset at) =>
            new(IntegrationId.Prowlarr, at, Connectivity.Reachable, AccessStatus.Authenticated, Compatibility.Tested, ServiceHealth.Healthy,
                "2.5.2", "v1", [new("statistics", CapabilityStatus.Available,
                    [new("slowestIndexerMeanResponseMs24h", slowest), new("indexersSlowerThanThreshold24h", count)])]);
        var slow = PipelineAlerts.Conditions(Polling(Service("prowlarr", Stats(41_250, 2, Now.AddMinutes(-5)))), null, Now);
        Check(slow.Single() is { Key: "media-slow-indexers" } notice
            && notice.Text == "2 Prowlarr indexer(s) averaged 30 s or more per query over the last day (slowest 41.3 s). Check Prowlarr indexers.",
            "Slow indexer alert: " + string.Join(",", slow.Select(n => n.Text)));
        Check(PipelineAlerts.Conditions(Polling(Service("prowlarr", Stats(25_900, 0, Now.AddMinutes(-5)))), null, Now).Length == 0,
            "YTS at 25.9 s (today's live value) must not alert at the 30 s threshold.");
        Check(PipelineAlerts.Conditions(Polling(Service("prowlarr", Stats(41_250, 2, Now.AddHours(-3)))), null, Now).Length == 0,
            "Statistics older than 2 h must not alert.");
    }

    private static PipelineView View(params (string Service, string Key, PipelineSeverity Severity, double AgeDays)[] downloads) =>
        View(downloads, truncated: null, unavailable: null);

    private static PipelineView View((string Service, string Key, PipelineSeverity Severity, double AgeDays)[] downloads,
        string? truncated, string? unavailable)
    {
        var sources = new[] { "radarr", "sonarr" }.Select(service => service == unavailable
            ? new PipelineSource(service, "unavailable", 0, 0, false, "network-unavailable")
            : new PipelineSource(service, "read", 5, service == truncated ? 900 : 5, service == truncated, null)).ToArray();
        return new(Now, sources, new Dictionary<string, int>(), new Dictionary<string, int>(), downloads
            .Where(d => d.Service != unavailable)
            .Select(d => new PipelineDownload(d.Service, d.Key, SecretTitle, 1,
                d.Severity == PipelineSeverity.Problem ? PipelineStage.MissingFiles : PipelineStage.Downloading,
                d.Severity, Now.AddDays(-d.AgeDays), 10, 5, SecretDetail, null)).ToArray());
    }

    private static void Baseline()
    {
        var media = Polling(Service("sonarr", Observation(IntegrationId.Sonarr)), Service("radarr", Observation(IntegrationId.Radarr)));
        // First scan after enabling: 40-day-old backlog is acknowledged, nothing alerts.
        var first = PipelineAlerts.Assess(null, media,
            View([("sonarr", "old1", PipelineSeverity.Problem, 40), ("sonarr", "old2", PipelineSeverity.Problem, 2), ("sonarr", "ok", PipelineSeverity.Info, 1)],
                truncated: null, unavailable: "radarr"), Now);
        Check(first.Conditions.Length == 0 && first.Next.BaselineKeys.SequenceEqual(["sonarr:old1", "sonarr:old2"])
            && first.Next.BaselineServices.SequenceEqual(["sonarr"]) && first.Next.BaselineAt == Now,
            "The existing backlog must be baselined on the first scan: " + string.Join(",", first.Next.BaselineKeys));

        // Later: a new stuck Sonarr download alerts; Radarr's first successful read is baselined, not alerted.
        var second = PipelineAlerts.Assess(first.Next, media,
            View(("sonarr", "old1", PipelineSeverity.Problem, 41), ("sonarr", "old2", PipelineSeverity.Problem, 3),
                ("sonarr", "new", PipelineSeverity.Problem, 2), ("radarr", "r-old", PipelineSeverity.Problem, 30)), Now);
        Check(second.Conditions.Single() is { Key: "media-downloads" } n && n.Text.StartsWith("1 download(s) have had problems")
            && second.Next.BaselineKeys.SequenceEqual(["radarr:r-old", "sonarr:old1", "sonarr:old2"]) && second.Next.BaselineAt == Now,
            "Only downloads that became stuck after the baseline may alert: " + string.Join(",", second.Conditions.Select(c => c.Text)));

        // A complete read prunes acknowledged downloads that left the queue or recovered; a truncated read does not.
        var truncated = PipelineAlerts.Assess(second.Next, media,
            View([("radarr", "r-old", PipelineSeverity.Problem, 30)], truncated: "sonarr", unavailable: null), Now);
        Check(truncated.Next.BaselineKeys.Contains("sonarr:old1"), "A truncated read must not prune the baseline.");
        var pruned = PipelineAlerts.Assess(truncated.Next, media,
            View(("sonarr", "old2", PipelineSeverity.Info, 3), ("radarr", "r-old", PipelineSeverity.Problem, 30)), Now);
        Check(pruned.Next.BaselineKeys.SequenceEqual(["radarr:r-old"]), "Gone or recovered downloads must leave the baseline.");
        var refailed = PipelineAlerts.Assess(pruned.Next, media,
            View(("sonarr", "old2", PipelineSeverity.Problem, 3), ("radarr", "r-old", PipelineSeverity.Problem, 30)), Now);
        Check(refailed.Conditions.Single().Key == "media-downloads", "A baselined download that fails again is a new problem.");

        // An unavailable pipeline keeps the baseline; disabling Media Management (or alerts) forgets it.
        Check(PipelineAlerts.Assess(pruned.Next, media, null, Now).Next.BaselineKeys.SequenceEqual(pruned.Next.BaselineKeys),
            "A failed pipeline read must keep the baseline.");
        Check(PipelineAlerts.Assess(pruned.Next, null, null, Now).Next == PipelineAlerts.Empty
            && PipelineAlerts.Assess(pruned.Next, new(false, true, null, []), null, Now).Next == PipelineAlerts.Empty,
            "Turning alerts or Media Management off must reset the baseline.");
        Check(!JsonSerializer.Serialize(pruned.Next).Contains(SecretTitle), "The baseline must hold keys only, never titles.");
    }

    private static void Recoveries()
    {
        var down = Polling(Service("bazarr", Observation(IntegrationId.Bazarr), firstFailure: Now.AddHours(-1)),
            Service("sonarr", Observation(IntegrationId.Sonarr, AccessStatus.AuthenticationFailed)));
        var first = PipelineAlerts.Assess(null, down, View(("sonarr", "a", PipelineSeverity.Info, 1)), Now);
        var (health, sent) = HealthAlerts.Evaluate(new DeskState.Diagnostics([], [], null, null), Now, false, 0, false, [], [],
            first.Conditions, first.Recoveries);
        health = PipelineAlerts.Acknowledge(HealthAlerts.Acknowledge(health with { Media = first.Next }, sent, Now), first.Next, sent);
        Check(health.Media!.Active.SequenceEqual(["media-access:sonarr", "media-down:bazarr"]), "Delivered media conditions must become active.");

        // Still failing: no recovery. Bazarr reachable but inside a new failure streak: no recovery either.
        var still = PipelineAlerts.Assess(health.Media, down, null, Now.AddMinutes(10));
        Check(still.Recoveries.Length == 0, "No recovery while the condition persists.");

        // Both recover: one-shot notices, delivered regardless of the 12 h throttle, then closed.
        var healthy = Polling(Service("bazarr", Observation(IntegrationId.Bazarr)), Service("sonarr", Observation(IntegrationId.Sonarr)));
        var later = Now.AddHours(1);
        var recovered = PipelineAlerts.Assess(health.Media, healthy, View(("sonarr", "a", PipelineSeverity.Info, 1)), later);
        Check(recovered.Recoveries.Select(n => n.Text).SequenceEqual(["Sonarr accepts the saved credentials again.", "Bazarr is returning usable data again."])
            && recovered.Next.Active.Length == 2, "Recovery text/order is wrong: " + string.Join(" | ", recovered.Recoveries.Select(n => n.Text)));
        var (h2, sent2) = HealthAlerts.Evaluate(new DeskState.Diagnostics([], [], null, null, Health: health), later, false, 0, false, [], [],
            recovered.Conditions, recovered.Recoveries);
        Check(sent2.Length == 2, "Recoveries must not be throttled.");
        var closed = PipelineAlerts.Acknowledge(HealthAlerts.Acknowledge(h2 with { Media = recovered.Next }, sent2, later), recovered.Next, sent2);
        Check(closed.Media!.Active.Length == 0 && !closed.LastSent.ContainsKey("media-access:sonarr")
            && !closed.LastSent.Keys.Any(key => key.StartsWith("recovered:", StringComparison.Ordinal)),
            "A delivered recovery must close the condition and reset its repeat timer.");
        Check(PipelineAlerts.Assess(closed.Media, healthy, null, later.AddMinutes(10)).Recoveries.Length == 0, "A recovery is announced once.");

        // Undelivered recovery stays pending and is offered again.
        Check(PipelineAlerts.Assess(health.Media, healthy, null, later).Recoveries.Length == 2, "An undelivered recovery must be retried.");

        // Downloads: recovery needs a complete read of every queue.
        var stuck = new PipelineAlerts.Tracking(["media-downloads"], ["sonarr", "radarr"], [], Now);
        Check(PipelineAlerts.Assess(stuck, healthy, View([], truncated: null, unavailable: "radarr"), later).Recoveries.Length == 0
            && PipelineAlerts.Assess(stuck, healthy, View([], truncated: "sonarr", unavailable: null), later).Recoveries.Length == 0
            && PipelineAlerts.Assess(stuck, healthy, null, later).Recoveries.Length == 0,
            "Missing or partial queue reads are not evidence that downloads recovered.");
        Check(PipelineAlerts.Assess(stuck, healthy, View(("sonarr", "x", PipelineSeverity.Problem, 0.5)), later).Recoveries.Single().Key
            == "recovered:media-downloads", "A complete read without stuck downloads recovers media-downloads.");

        // Indexers: needs fresh Prowlarr data showing zero.
        var backoff = new PipelineAlerts.Tracking(["media-indexers"], [], [], null);
        Check(PipelineAlerts.Assess(backoff, Polling(Service("prowlarr", Observation(IntegrationId.Prowlarr, backoff: 0, at: later.AddMinutes(-5)))), null, later)
                .Recoveries.Single().Text == "No Prowlarr indexers are disabled any more."
            && PipelineAlerts.Assess(backoff, Polling(Service("prowlarr", Observation(IntegrationId.Prowlarr, backoff: 0, at: later.AddHours(-3)))), null, later)
                .Recoveries.Length == 0, "Indexer recovery needs fresh data.");

        // A service removed from Media Management is forgotten silently.
        var removed = PipelineAlerts.Assess(health.Media, Polling(Service("sonarr", Observation(IntegrationId.Sonarr))), null, later);
        Check(removed.Recoveries.Single().Key == "recovered:media-access:sonarr" && removed.Next.Active.SequenceEqual(["media-access:sonarr"]),
            "A removed service's condition must be dropped without a notice.");
    }

    private static void StateCompatibility()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        // State saved by the previous build has no "media" member.
        var legacy = JsonSerializer.Deserialize<HealthAlerts.State>("""{"lastSent":{"storage":"2026-12-01T00:00:00+00:00"},"recentTranscodes":[],"tasks":[]}""", options)!;
        Check(legacy.Media is null && legacy.LastSent.Count == 1, "Old saved alert state must still load.");
        var state = legacy with { Media = new(["media-downloads"], ["sonarr"], ["sonarr:abc"], Now) };
        var round = JsonSerializer.Deserialize<HealthAlerts.State>(JsonSerializer.Serialize(state, options), options)!;
        Check(round.Media!.Active.SequenceEqual(["media-downloads"]) && round.Media.BaselineKeys.SequenceEqual(["sonarr:abc"]) && round.Media.BaselineAt == Now,
            "Alert tracking must survive a save and load.");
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
