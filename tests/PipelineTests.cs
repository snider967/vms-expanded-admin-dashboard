using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;
using static Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline.ArrQueuePipeline;

internal static class PipelineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);
    private static readonly string HashA = new('A', 40);
    private static readonly string HashB = new('b', 40);
    private static readonly string HashC = new('c', 64);

    internal static async Task Run()
    {
        Classification();
        await QueuePagingAndGrouping();
        await TorrentLookups();
        await ServiceCachingAndGating();
        Console.WriteLine("Pipeline classification, queue paging/grouping/truncation, torrent lookup and cached service gating passed.");
    }

    private static void Classification()
    {
        static QueueRow Row(string? status = null, string? tracked = null, string? state = null, string? error = null, double ageHours = 1) =>
            new("k", "t", status, tracked, state, error, error, Now.AddHours(-ageHours), null, null);
        (QueueRow Row, PipelineStage Stage, PipelineSeverity Severity)[] cases =
        [
            (Row("delay"), PipelineStage.Pending, PipelineSeverity.Info),
            (Row("downloadclientunavailable"), PipelineStage.Pending, PipelineSeverity.Info),
            (Row("delay", state: "downloading"), PipelineStage.Warning, PipelineSeverity.Attention),
            (Row("completed", "warning", "failedpending"), PipelineStage.Failed, PipelineSeverity.Problem),
            (Row("failed"), PipelineStage.Failed, PipelineSeverity.Problem),
            (Row("completed", "warning", "importblocked"), PipelineStage.ImportBlocked, PipelineSeverity.Problem),
            (Row("completed", "warning", "importpending"), PipelineStage.ImportBlocked, PipelineSeverity.Problem),
            (Row("completed", "ok", "importpending"), PipelineStage.ImportWaiting, PipelineSeverity.Info),
            (Row("completed", "ok", "importing"), PipelineStage.ImportWaiting, PipelineSeverity.Info),
            (Row("warning", "ok", "downloading", "qBittorrent is reporting missing files"), PipelineStage.MissingFiles, PipelineSeverity.Problem),
            (Row("warning", "ok", "downloading", "The download is stalled with no connections"), PipelineStage.Stalled, PipelineSeverity.Attention),
            (Row("queued", "ok", "downloading", "qBittorrent is downloading metadata", 2), PipelineStage.FetchingMetadata, PipelineSeverity.Info),
            (Row("queued", "ok", "downloading", "qBittorrent is downloading metadata", 7), PipelineStage.FetchingMetadata, PipelineSeverity.Attention),
            (Row("warning", "warning", "downloading", "Something new"), PipelineStage.Warning, PipelineSeverity.Attention),
            (Row("warning", "error", "downloading"), PipelineStage.Warning, PipelineSeverity.Problem),
            (Row("queued", "ok", "downloading"), PipelineStage.Downloading, PipelineSeverity.Info),
            (Row("future"), PipelineStage.Warning, PipelineSeverity.Attention)
        ];
        foreach (var (row, stage, severity) in cases)
            Check(Classify(row, Now) == (stage, severity), $"Classification of {row.Status}/{row.TrackedStatus}/{row.TrackedState}/{row.ErrorMessage} is wrong.");
        Check(Hash(HashA) == HashA.ToLowerInvariant() && Hash(HashC) == HashC && Hash("SABnzbd_nzo_123") is null && Hash(new string('g', 40)) is null,
            "Only v1/v2 hex info-hashes may correlate.");
        static QueueRow Ep(int? season, int? episode, int? absolute = null) =>
            new("k", "t", "queued", "ok", "downloading", null, null, null, null, null, 1, season, episode, absolute);
        Check(EpisodeRanges([Ep(0, 1), Ep(1, 1), Ep(1, 2), Ep(1, 3), Ep(3, 10)]) == "S00E01, S01E01–E03, S03E10"
            && EpisodeRanges([Ep(1, 1, 1089), Ep(1, 2, null)]) == "S01E01–E02"
            && EpisodeRanges([Ep(1, 1), Ep(1, 1)]) == "S01E01" && EpisodeRanges([Ep(null, 3), Ep(1, null)]) is null,
            "Episode range formatting is wrong.");
        var many = EpisodeRanges(Enumerable.Range(1, 200).Select(index => Ep(index, 1)).ToArray())!;
        Check(many.Length < ArrQueuePipeline.EpisodeTextLimit + 20 && many.EndsWith(" more)", StringComparison.Ordinal) && many.StartsWith("S01E01, S02E01"),
            "Long episode lists must be bounded: " + many);
        Check(QueueRow.Parse(System.Text.Json.JsonDocument.Parse("""{"id":1,"episode":{"seasonNumber":-1,"episodeNumber":-2,"absoluteEpisodeNumber":"7"}}""").RootElement)
            is { Season: null, Episode: null, Absolute: null }, "Invalid episode numbers must be ignored.");
        Check(Clean("a\u0000b\nc") == "abc" && Clean("   ") is null && Clean(new string('x', 400))!.Length == 301, "Text cleanup is wrong.");
    }

    private static async Task QueuePagingAndGrouping()
    {
        var handler = new QueueHandler { Total = 600 };
        var reader = new ArrQueuePipeline(new(new HttpClient(handler)));
        var sonarr = new IntegrationConnection(new("https://sonarr.example/base/"), Authentication.ApiKey, null, "queue-key");
        var result = await reader.Read(IntegrationId.Sonarr, sonarr, Now, CancellationToken.None);
        Check(result.Source is { Service: "sonarr", Status: "read", Rows: 600, TotalRecords: 600, Truncated: false }
            && handler.Pages.SequenceEqual([1, 2, 3]) && handler.Queries.All(query => query.Contains("pageSize=250")
                && query.Contains("includeUnknownSeriesItems=true") && query.Contains("includeEpisode=true")),
            "Queue paging must read every page once with the service's query.");
        var pack = result.Downloads.Single(download => download.Key == HashA.ToLowerInvariant());
        Check(pack is { Items: 3, Stage: PipelineStage.MissingFiles, Severity: PipelineSeverity.Problem, Size: 3000, SizeLeft: 1500 }
            && pack.Title == "Season pack" && pack.Added == Now.AddDays(-60) && pack.Detail == "qBittorrent is reporting missing files",
            "A multi-row download must keep its worst stage, earliest row, largest size and the cleaned title.");
        Check(pack.Episodes == "S01E01–E02, S01E04 · absolute 1–2, 4" && !System.Text.Json.JsonSerializer.Serialize(pack).Contains("Private episode title"),
            "Episode ranges are wrong or leak episode titles: " + pack.Episodes);
        var import = result.Downloads.Single(download => download.Key == HashB);
        Check(import.Episodes == "S02E05", "A row without absolute numbering shows season/episode only: " + import.Episodes);
        Check(result.Downloads.Single(download => download.Key == "row:7").Episodes is null, "Rows without episode data have no episode text.");
        Check(import is { Stage: PipelineStage.ImportBlocked, Detail: "Single episode file contains all episodes" },
            "Import warnings must use the first status message as detail.");
        Check(result.Downloads.Any(download => download.Key == "row:7" && download.Stage == PipelineStage.Pending)
            && result.Downloads.Any(download => download.Key == "row:8" && download.Title == "Untitled download"),
            "Rows without a usable hash need a stable row key.");
        Check(result.Downloads.Count(download => download.Stage == PipelineStage.Downloading) == 595, "Healthy rows were lost or merged.");

        handler.Radarr = true;
        handler.Pages.Clear();
        handler.Total = 2500;
        var truncated = await reader.Read(IntegrationId.Radarr, new(new("https://radarr.example/"), Authentication.ApiKey, null, "queue-key"),
            Now, CancellationToken.None);
        Check(truncated.Source is { Service: "radarr", Rows: 2000, TotalRecords: 2500, Truncated: true } && handler.Pages.Count == MaximumPages
            && handler.Queries.Last().Contains("includeUnknownMovieItems=true") && !handler.Queries.Last().Contains("includeEpisode"), "Large queues must stop at the page limit and say so.");

        handler.Radarr = false;
        handler.FailPage = 2;
        var failed = await reader.Read(IntegrationId.Sonarr, sonarr, Now, CancellationToken.None);
        Check(failed.Source is { Status: "unavailable", DiagnosticCode: "service-unavailable" } && failed.Downloads.Count == 0,
            "A failed page must not publish a partial pipeline.");
        handler.FailPage = 0;
        handler.Total = 3;
        handler.NullRow = true;
        var unparseable = await reader.Read(IntegrationId.Sonarr, sonarr, Now, CancellationToken.None);
        Check(unparseable.Source is { Status: "read", Rows: 3, TotalRecords: 3, Truncated: false } && unparseable.Downloads.Count == 2,
            "An unparseable row must be skipped without flagging the queue as truncated.");
        handler.NullRow = false;
        handler.Malformed = true;
        var malformed = await reader.Read(IntegrationId.Sonarr, sonarr, Now, CancellationToken.None);
        Check(malformed.Source is { Status: "unavailable", DiagnosticCode: "invalid-response" }, "A changed queue shape must be reported.");
        Check(handler.Methods.All(method => method == HttpMethod.Get), "Queue reads must be GET only.");
    }

    private static async Task TorrentLookups()
    {
        var handler = new TorrentHandler();
        var lookup = new TorrentLookup(new(new HttpClient(handler)));
        var connection = new IntegrationConnection(new("https://qbt.example/"), Authentication.Session, "admin", "qbt-secret");
        var hashes = Enumerable.Range(0, 60).Select(index => index.ToString("x40")).Append("not-a-hash").Append(HashA).ToArray();
        var result = await lookup.Read(connection, hashes, CancellationToken.None);
        Check(result.DiagnosticCode is null && handler.Logins == 1 && handler.Reads == 2
            && handler.RequestedHashes.Count == 61 && !handler.RequestedHashes.Contains("not-a-hash"),
            "Hashes must be validated, de-duplicated and requested in chunks after one login.");
        var known = result.Torrents[HashA.ToLowerInvariant()];
        Check(known is { State: "stalledDL", Progress: 1, DownloadBytesPerSecond: 2048, Seeds: 3, EtaSeconds: null }
            && result.Torrents["0".PadLeft(40, '0')].State == "unknown" && !result.Torrents.ContainsKey(new string('f', 40)),
            "Torrent fields must be bounded and unrequested torrents ignored.");
        Check(await lookup.Read(connection, ["nothing"], CancellationToken.None) is { Torrents.Count: 0, DiagnosticCode: null } && handler.Logins == 1,
            "No valid hash means no login or request.");
        await LoginRationing();
    }

    // 0.8.1.1: the pipeline reuses a qBittorrent session and backs off after a rejected login, so repeated
    // dashboard refreshes can never trip qBittorrent's failed-login ban (5 by default).
    private static async Task LoginRationing()
    {
        var clock = new MovableClock();
        var handler = new TorrentHandler();
        var lookup = new TorrentLookup(new(new HttpClient(handler)), clock);
        var connection = new IntegrationConnection(new("https://qbt.example/"), Authentication.Session, "admin", "qbt-secret");
        for (var index = 0; index < 5; index++) await lookup.Read(connection, [HashA], CancellationToken.None);
        Check(handler.Logins == 1 && handler.Reads == 5, "A working session must be reused: " + handler.Logins + " logins.");
        clock.Now += TorrentLookup.SessionReuse;
        await lookup.Read(connection, [HashA], CancellationToken.None);
        Check(handler.Logins == 2, "The session is renewed after the reuse window.");

        handler.ExpireNextRead = true;
        var renewed = await lookup.Read(connection, [HashA], CancellationToken.None);
        Check(renewed.DiagnosticCode is null && renewed.Torrents.Count == 1 && handler.Logins == 3,
            "An expired reused session triggers exactly one new login and the read still succeeds.");

        handler.RejectLogin = true;
        clock.Now += TorrentLookup.SessionReuse;
        Check((await lookup.Read(connection, [HashA], CancellationToken.None)).DiagnosticCode == "authentication-failed" && handler.Logins == 4,
            "A rejected qBittorrent login must be reported as an authentication failure.");
        for (var index = 0; index < 20; index++)
        {
            clock.Now += TimeSpan.FromMinutes(1);
            Check((await lookup.Read(connection, [HashA], CancellationToken.None)).DiagnosticCode == "authentication-failed", "Still refused.");
        }
        Check(handler.Logins == 4, "No further login during the back-off: " + handler.Logins);
        var changed = new IntegrationConnection(new("https://qbt.example/"), Authentication.Session, "admin", "new-secret");
        handler.RejectLogin = false;
        Check((await lookup.Read(changed, [HashA], CancellationToken.None)).DiagnosticCode is null && handler.Logins == 5,
            "Changed credentials may log in straight away.");
        handler.RejectLogin = true;
        var old = new TorrentLookup(new(new HttpClient(handler)), clock);
        await old.Read(connection, [HashA], CancellationToken.None);
        clock.Now += TorrentLookup.RejectionBackoff;
        await old.Read(connection, [HashA], CancellationToken.None);
        Check(handler.Logins == 7, "After the back-off one new attempt is allowed.");
    }

    private sealed class MovableClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 9, 22, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task ServiceCachingAndGating()
    {
        var temp = Directory.CreateTempSubdirectory("vms-pipeline-");
        try
        {
            var clock = new Clock();
            var queue = new QueueHandler { Total = 3 };
            var torrents = new TorrentHandler();
            var router = new Router(queue, torrents);
            var service = new PipelineService(temp.FullName, new(new HttpClient(router)), clock);
            var settings = new MediaManagementSettings(temp.FullName);
            Check((await service.Read(false, CancellationToken.None)).Outcome == PipelineReadOutcome.Disabled && router.Requests == 0,
                "A disabled feature must not contact any service.");
            settings.SetIntegration("sonarr", true, "https://sonarr.example/base/", "apiKey", null, "queue-key", false, 300, 10);
            settings.SetIntegration("qbittorrent", true, "https://qbt.example/", "session", "admin", "qbt-secret", false, 300, 10);
            Check((await service.Read(false, CancellationToken.None)).Outcome == PipelineReadOutcome.Disabled && router.Requests == 0,
                "The global Media Management switch gates the pipeline.");
            settings.SetEnabled(true);
            var (outcome, view) = await service.Read(false, CancellationToken.None);
            Check(outcome == PipelineReadOutcome.Completed && view is not null && view.Downloads.Length == 3
                && view.Downloads[0].Severity == PipelineSeverity.Problem && view.Downloads[^1].Severity == PipelineSeverity.Info
                && view.Downloads[0].Torrent?.State == "stalledDL"
                && view.Sources.Select(source => source.Service).SequenceEqual(["sonarr", "qbittorrent"])
                && view.StageCounts["missingFiles"] == 1 && view.SeverityCounts["problem"] == 2,
                "The pipeline must merge queues and torrent state, sorted by severity.");
            var requests = router.Requests;
            clock.Now = clock.Now.AddSeconds(10);
            Check((await service.Read(true, CancellationToken.None)).View == view && router.Requests == requests,
                "A forced refresh inside the spacing window must reuse the cache.");
            clock.Now = clock.Now.AddSeconds(20);
            Check((await service.Read(false, CancellationToken.None)).View == view && router.Requests == requests,
                "A normal read inside the cache lifetime must reuse the cache.");
            var refreshed = await service.Read(true, CancellationToken.None);
            Check(refreshed.View != view && router.Requests > requests, "A forced refresh after the spacing window must re-read.");
            requests = router.Requests;
            settings.SetIntegration("sonarr", true, "https://sonarr.example/base/", "apiKey", null, "rotated-key", false, 300, 10);
            Check((await service.Read(false, CancellationToken.None)).View != refreshed.View && router.Requests > requests,
                "Changed credentials must invalidate the cache.");

            router.Block = new TaskCompletionSource();
            clock.Now = clock.Now.AddMinutes(5);
            var first = service.Read(false, CancellationToken.None);
            await router.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check((await service.Read(false, CancellationToken.None)).Outcome == PipelineReadOutcome.Busy, "Concurrent reads must not overlap.");
            router.Block.SetResult();
            Check((await first).Outcome == PipelineReadOutcome.Completed, "The in-flight read must complete.");
            Check(!JsonSerializer.Serialize((await service.Read(false, CancellationToken.None)).View).Contains("secret"),
                "The pipeline view must not carry credentials.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = PipelineTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class QueueHandler : HttpMessageHandler
    {
        internal int Total { get; set; }
        internal bool Radarr { get; set; }
        internal int FailPage { get; set; }
        internal bool Malformed { get; set; }
        internal bool NullRow { get; set; }
        internal List<int> Pages { get; } = [];
        internal List<string> Queries { get; } = [];
        internal List<HttpMethod> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Respond(request));

        internal HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Methods.Add(request.Method);
            var uri = request.RequestUri!;
            Check(uri.AbsolutePath.EndsWith("/api/v3/queue", StringComparison.Ordinal) && request.Headers.GetValues("X-Api-Key").Any(),
                "Unexpected queue request.");
            Queries.Add(uri.Query);
            var page = int.Parse(uri.Query.Split("page=")[1].Split('&')[0]);
            Pages.Add(page);
            if (page == FailPage) return Json("{}", HttpStatusCode.InternalServerError);
            if (Malformed) return Json("""{"records":[]}""");
            var start = (page - 1) * PageSize;
            var count = Math.Max(0, Math.Min(PageSize, Total - start));
            var rows = Enumerable.Range(start, count).Select(Row);
            return Json("{\"totalRecords\":" + Total + ",\"records\":[" + string.Join(",", rows) + "]}");
        }

        private string Row(int index)
        {
            if (NullRow && index == 1) return "null";
            if (Radarr || Total <= 3) return Small(index);
            return index switch
            {
                0 => $$"""{"id":0,"downloadId":"{{HashA}}","title":"Season\u0007 pack","status":"warning","trackedDownloadStatus":"ok","trackedDownloadState":"downloading","errorMessage":"qBittorrent is reporting missing files","added":"{{Now.AddDays(-60):O}}","size":3000,"sizeleft":1500,"episode":{"seasonNumber":1,"episodeNumber":4,"absoluteEpisodeNumber":4,"title":"Private episode title","overview":"x"} }""",
                1 => $$"""{"id":1,"downloadId":"{{HashA.ToLowerInvariant()}}","title":"Season pack","status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading","added":"{{Now.AddDays(-59):O}}","size":3000,"sizeleft":1500,"episode":{"seasonNumber":1,"episodeNumber":1,"absoluteEpisodeNumber":1} }""",
                2 => $$"""{"id":2,"downloadId":"{{HashA}}","title":"Season pack","status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading","added":"{{Now.AddDays(-58):O}}","size":3000,"sizeleft":1000,"episode":{"seasonNumber":1,"episodeNumber":2,"absoluteEpisodeNumber":2} }""",
                3 => $$"""{"id":3,"downloadId":"{{HashB}}","title":"Import","status":"completed","trackedDownloadStatus":"warning","trackedDownloadState":"importPending","statusMessages":[{"title":"file.mkv","messages":["Single episode file contains all episodes"]}],"episode":{"seasonNumber":2,"episodeNumber":5} }""",
                4 => """{"id":7,"downloadId":"SABnzbd_nzo_1","title":"Delayed","status":"delay","trackedDownloadStatus":null,"trackedDownloadState":null}""",
                5 => """{"id":8,"status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading"}""",
                _ => $$"""{"id":{{index + 10}},"downloadId":"{{index.ToString("x40")}}","title":"Item {{index}}","status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading"}"""
            };
        }

        private static string Small(int index) => index switch
        {
            0 => $$"""{"id":0,"downloadId":"{{HashA}}","title":"Stalled pack","status":"warning","trackedDownloadStatus":"ok","trackedDownloadState":"downloading","errorMessage":"qBittorrent is reporting missing files","added":"{{Now.AddDays(-3):O}}"}""",
            1 => $$"""{"id":1,"downloadId":"{{HashB}}","title":"Blocked","status":"completed","trackedDownloadStatus":"warning","trackedDownloadState":"importBlocked","added":"{{Now.AddDays(-2):O}}"}""",
            _ => $$"""{"id":{{index}},"downloadId":"{{index.ToString("x40")}}","title":"Healthy","status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading"}"""
        };
    }

    private sealed class TorrentHandler : HttpMessageHandler
    {
        internal int Logins { get; private set; }
        internal int Reads { get; private set; }
        internal bool RejectLogin { get; set; }
        internal bool ExpireNextRead { get; set; }
        internal HashSet<string> RequestedHashes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Respond(request));

        internal HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/v2/auth/login")
            {
                Check(request.Method == HttpMethod.Post, "Login must be the only POST.");
                Logins++;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RejectLogin ? "Fails." : "Ok.") };
                response.Headers.Add("Set-Cookie", "SID=fixture-session; HttpOnly; path=/");
                return response;
            }
            Check(request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/v2/torrents/info"
                && request.Headers.GetValues("Cookie").Single() == "SID=fixture-session", "Torrent reads must be authenticated GETs.");
            if (ExpireNextRead)
            {
                ExpireNextRead = false;
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            Reads++;
            var requested = Uri.UnescapeDataString(uri.Query["?hashes=".Length..]).Split('|');
            Check(requested.Length <= TorrentLookup.HashesPerRequest, "Too many hashes in one request.");
            RequestedHashes.UnionWith(requested);
            var rows = requested.Select(hash => hash == HashA.ToLowerInvariant()
                    ? $$"""{"hash":"{{HashA}}","state":"stalledDL","progress":1.7,"dlspeed":2048,"num_seeds":3,"eta":8640000,"tracker":"secret-tracker"}"""
                    : $$"""{"hash":"{{hash}}","state":"<b>","progress":0.25,"dlspeed":-5}""")
                .Append($$"""{"hash":"{{new string('f', 40)}}","state":"uploading"}""");
            return Json("[" + string.Join(",", rows) + "]");
        }
    }

    private sealed class Router(QueueHandler queue, TorrentHandler torrents) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal TaskCompletionSource? Block { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Block is { } block)
            {
                Entered.TrySetResult();
                await block.Task.WaitAsync(cancellationToken);
            }
            return request.RequestUri!.Host == "qbt.example" ? torrents.Respond(request) : queue.Respond(request);
        }
    }
}
