using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Opt-in live check: `dotnet run --project tests/Trends.csproj -- --live`.
// Runs each production adapter once against services named in environment variables:
//   RAD_LIVE_<SERVICE>_URL, RAD_LIVE_<SERVICE>_KEY and, for Session/Basic, RAD_LIVE_<SERVICE>_USER.
// Services without both variables are skipped. Adapters only issue GET requests, except qBittorrent's
// session login, which runs only when its URL, user and key are all supplied. Output carries statuses,
// versions and counts only: never credentials, URLs or response bodies.
internal static class LiveValidation
{
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal sealed record Result(string Service, string Outcome, IntegrationObservation? Observation);

    internal static async Task<int> Run(TextWriter writer)
    {
        var http = IntegrationHttp.Shared;
        IReadOnlyIntegrationAdapter[] adapters =
        [
            new SonarrAdapter(http), new RadarrAdapter(http), new BazarrAdapter(http), new ProwlarrAdapter(http),
            new SeerrAdapter(http), new QBittorrentAdapter(http), new GluetunAdapter(http)
        ];
        var results = new List<Result>();
        foreach (var adapter in adapters)
        {
            var definition = IntegrationRegistry.Resolve(adapter.Id.ToString());
            var connection = FromEnvironment(definition);
            if (connection is null)
            {
                results.Add(new(definition.Key, "skipped", null));
                continue;
            }
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var observation = await adapter.ObserveAsync(connection, budget.Token);
            results.Add(new(definition.Key, Classify(observation), observation));
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(results, Output));
        return results.Any(result => result.Outcome == "failed") ? 1 : 0;
    }

    // `-- --live --pipeline`: reads the Sonarr/Radarr queues (GET only) and prints counts per stage,
    // severity and age. Release titles and status text are deliberately not printed.
    internal static async Task<int> RunPipeline(TextWriter writer)
    {
        var reader = new ArrQueuePipeline(IntegrationHttp.Shared);
        var now = DateTimeOffset.UtcNow;
        var failed = false;
        var sources = new List<PipelineSource>();
        var all = new List<PipelineDownload>();
        foreach (var id in new[] { IntegrationId.Sonarr, IntegrationId.Radarr })
        {
            var connection = FromEnvironment(IntegrationRegistry.Resolve(id.ToString()));
            if (connection is null) continue;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await reader.Read(id, connection, now, budget.Token);
            failed |= result.Source.Status != "read";
            sources.Add(result.Source);
            all.AddRange(result.Downloads);
            var summary = new
            {
                result.Source,
                Downloads = result.Downloads.Count,
                Stages = result.Downloads.GroupBy(d => d.Stage).ToDictionary(g => g.Key.ToString(), g => g.Count()),
                Severity = result.Downloads.GroupBy(d => d.Severity).ToDictionary(g => g.Key.ToString(), g => g.Count()),
                OldestProblemDays = result.Downloads.Where(d => d.Severity == PipelineSeverity.Problem && d.Added is not null)
                    .Select(d => Math.Round((now - d.Added!.Value).TotalDays, 1)).DefaultIfEmpty().Max(),
                LargestDownloadItems = result.Downloads.Select(d => d.Items).DefaultIfEmpty().Max(),
                WithEpisodeRanges = result.Downloads.Count(d => d.Episodes is not null),
                LongestEpisodeText = result.Downloads.Select(d => d.Episodes?.Length ?? 0).DefaultIfEmpty().Max()
            };
            await writer.WriteLineAsync(JsonSerializer.Serialize(summary, Output));
        }
        // What the diagnostic scan and digest would send (counts only; nothing is sent here).
        var view = new PipelineView(now, sources.ToArray(), new Dictionary<string, int>(), new Dictionary<string, int>(), all.ToArray());
        var preview = new
        {
            Alerts = PipelineAlerts.Conditions(null, view, now).Select(notice => notice.Text),
            // With the first-enable baseline (Q6): what the first scan after turning alerts on would send.
            FirstScanAfterEnabling = PipelineAlerts.Assess(null, new MediaPolling.PollingView(true, true, true, []), view, now)
                is var first ? new { Alerts = first.Conditions.Select(notice => notice.Text), KnownDownloads = first.Next.BaselineKeys.Length } : null,
            Digest = PipelineAlerts.DigestLines(new MediaPolling.PollingView(true, true, true, []), view, now)
        };
        await writer.WriteLineAsync(JsonSerializer.Serialize(preview, Output));
        return failed ? 1 : 0;
    }

    // `-- --live --actions`: read-only preview of Stage 14. For each download whose import is blocked, asks the
    // Arr which files it found (GET manualimport) and counts what the guarded import would send; reads Seerr's
    // pending requests. Nothing is executed. Prints counts only.
    internal static async Task<int> RunActions(TextWriter writer)
    {
        var temp = Directory.CreateTempSubdirectory("vms-live-");
        try
        {
            var http = IntegrationHttp.Shared;
            var actions = new Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions.GuardedActions(temp.FullName,
                new PipelineService(temp.FullName, http, TimeProvider.System), http, TimeProvider.System);
            var reader = new ArrQueuePipeline(http);
            foreach (var id in new[] { IntegrationId.Sonarr, IntegrationId.Radarr })
            {
                var connection = FromEnvironment(IntegrationRegistry.Resolve(id.ToString()));
                if (connection is null) continue;
                using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var result = await reader.Read(id, connection, DateTimeOffset.UtcNow, budget.Token);
                var blocked = result.Downloads.Where(d => d.Stage == PipelineStage.ImportBlocked && ArrQueuePipeline.Hash(d.Key) is not null).ToArray();
                int importable = 0, nothing = 0, failed = 0, files = 0, rejected = 0, candidates = 0;
                foreach (var download in blocked)
                {
                    try
                    {
                        var plan = await actions.PlanImport(id, connection, download.Key, budget.Token);
                        if (plan is null) nothing++;
                        else { importable++; files += plan.Files; rejected += plan.Rejected; candidates += plan.Candidates; }
                    }
                    catch (IntegrationReadException) { failed++; }
                }
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { Service = id.ToString(), ImportBlocked = blocked.Length,
                    WouldImport = importable, NothingImportable = nothing, ReadFailed = failed, FilesToImport = files,
                    RejectedInImportable = rejected, CandidatesInImportable = candidates }, Output));
            }
            if (FromEnvironment(IntegrationRegistry.Resolve("seerr")) is { } seerr)
            {
                // The key stays in memory: the reader gets the connection directly, nothing is saved.
                var view = await new Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions.SeerrRequests(() => seerr, http)
                    .ReadPending(CancellationToken.None);
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { Seerr = view.Status, view.DiagnosticCode, Pending = view.Total,
                    Listed = view.Requests.Length, WithTitles = view.Requests.Count(r => !r.Title.Contains("(TMDB ", StringComparison.Ordinal)) }, Output));
            }
            return 0;
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // A configured service passes when it authenticated and every capability was read.
    internal static string Classify(IntegrationObservation observation) =>
        observation.Access == AccessStatus.Authenticated && observation.Connectivity == Connectivity.Reachable
            && observation.Capabilities.All(cap => cap.Status == CapabilityStatus.Available)
            ? "passed"
            : observation.Access == AccessStatus.Authenticated ? "partial" : "failed";

    private static IntegrationConnection? FromEnvironment(IntegrationDefinition definition)
    {
        var prefix = "RAD_LIVE_" + definition.Key.ToUpperInvariant() + "_";
        var url = Environment.GetEnvironmentVariable(prefix + "URL");
        var key = Environment.GetEnvironmentVariable(prefix + "KEY");
        var user = Environment.GetEnvironmentVariable(prefix + "USER");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrEmpty(key)) return null;
        var mode = definition.AuthenticationModes[0];
        if (mode is Authentication.Session or Authentication.Basic && string.IsNullOrEmpty(user)) return null;
        return new IntegrationConnection(IntegrationEndpoint.Parse(url), mode,
            mode is Authentication.Session or Authentication.Basic ? user : null, key);
    }
}
