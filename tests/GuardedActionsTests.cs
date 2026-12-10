using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

internal static class GuardedActionsTests
{
    private static readonly string HashA = new('a', 40);
    private static readonly string HashB = new('b', 40);
    private const string Admin = "11111111-1111-1111-1111-111111111111";
    private const string Other = "22222222-2222-2222-2222-222222222222";

    internal static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("vms-actions-");
        try
        {
            var clock = new Clock();
            var services = new Services();
            var http = new IntegrationHttp(new HttpClient(services));
            var pipeline = new PipelineService(temp.FullName, http, clock);
            var actions = new GuardedActions(temp.FullName, pipeline, http, clock);
            var settings = new MediaManagementSettings(temp.FullName);
            settings.SetIntegration("sonarr", true, "https://sonarr.example/", "apiKey", null, "sonarr-key", false, 300, 10);
            settings.SetIntegration("radarr", true, "https://radarr.example/", "apiKey", null, "radarr-key", false, 300, 10);
            settings.SetIntegration("qbittorrent", true, "https://qbt.example/", "session", "admin", "qbt-secret", false, 300, 10);
            settings.SetEnabled(true);

            // Off by default: no preview, no write.
            Check(actions.ReadSettings() is { Enabled.Length: 0, Available.Length: 6 }, "Actions must default to off.");
            Check((await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Outcome == ActionOutcome.Disabled
                && services.Writes.Count == 0, "A disabled action must not preview or write.");
            Throws(() => actions.SetEnabled(["delete-everything"]), "Unknown action names must be rejected.");
            Check(actions.SetEnabled(["torrent-recheck", "arr-search", "arr-search"]).Enabled.SequenceEqual(["arr-search", "torrent-recheck"]),
                "Enabled actions must be de-duplicated and stored.");

            // Preview: describes, binds a token, sends nothing.
            var (outcome, preview) = await actions.Preview("arr-search", HashA, Admin, CancellationToken.None);
            Check(outcome == ActionOutcome.Completed && preview is { Service: "sonarr", Targets: 2 }
                && preview.Description == "Ask Sonarr to search again for 2 episode(s) in this download."
                && preview.Token.Length == 64 && preview.Token.All(char.IsAsciiHexDigitLower) && preview.ExpiresAt == clock.Now + GuardedActions.TokenLifetime
                && services.Writes.Count == 0, "Preview must describe the action without sending it.");
            Check((await actions.Preview("arr-search", new string('9', 40), Admin, CancellationToken.None)).Outcome == ActionOutcome.NotFound,
                "Only downloads in the current pipeline can be targeted.");
            Check((await actions.Preview("torrent-resume", HashA, Admin, CancellationToken.None)).Outcome == ActionOutcome.Disabled,
                "A preview for a disabled action must be refused.");
            Check((await actions.Preview("arr-search", "row:5", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable
                && (await actions.Preview("torrent-recheck", "row:5", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable,
                "Downloads without item IDs or a hash have no applicable action.");

            // Tokens are bound to the administrator and single use.
            Check((await actions.Execute(preview!.Token, Other, CancellationToken.None)).Outcome == ActionOutcome.Expired
                && (await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Expired
                && services.Writes.Count == 0, "A token used by another user must be consumed without acting.");

            // Sonarr search: exact command and audit trail.
            preview = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!;
            Check((await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Completed,
                "The confirmed search must complete.");
            var write = services.Writes.Single();
            Check(write.Host == "sonarr.example" && write.Path == "/api/v3/command" && write.ApiKey == "sonarr-key"
                && write.Body == """{"name":"EpisodeSearch","episodeIds":[11,12]}""", "Wrong Sonarr command: " + write.Body);
            Check((await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Expired
                && services.Writes.Count == 1, "A token must not be reusable.");
            var audit = actions.ReadAudit();
            Check(audit.Length == 2 && audit[0] is { Outcome: "attempted", Action: "arr-search", Service: "sonarr", Targets: 2, User: Admin }
                && audit[1].Outcome == "completed" && audit.All(entry => entry.Key == HashA),
                "The audit must record the attempt before the result.");

            // Radarr search uses MoviesSearch.
            preview = (await actions.Preview("arr-search", HashB, Admin, CancellationToken.None)).Preview!;
            await actions.Execute(preview.Token, Admin, CancellationToken.None);
            Check(services.Writes[^1] is { Host: "radarr.example", Body: """{"name":"MoviesSearch","movieIds":[77]}""" }, "Wrong Radarr command.");

            // Expiry.
            preview = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!;
            clock.Now += GuardedActions.TokenLifetime;
            Check((await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Expired, "Tokens must expire.");

            // qBittorrent recheck: login, then a form POST with the hash and a same-origin Referer.
            var writes = services.Writes.Count;
            preview = (await actions.Preview("torrent-recheck", HashA, Admin, CancellationToken.None)).Preview!;
            Check(preview.Description.StartsWith("Ask qBittorrent to recheck"), "Recheck preview text.");
            await actions.Execute(preview.Token, Admin, CancellationToken.None);
            Check(services.Writes.Skip(writes).Select(w => w.Path).SequenceEqual(["/api/v2/torrents/recheck"])
                && services.AllPosts[^2].Path == "/api/v2/auth/login"
                && services.Writes[^1] is { Body: "hashes=" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Cookie: "SID=fixture", Referer: "https://qbt.example/" },
                "Wrong qBittorrent recheck request.");

            // Resume falls back from start (qBittorrent 5) to resume (4.x).
            actions.SetEnabled(["arr-search", "torrent-recheck", "torrent-resume"]);
            services.StartMissing = true;
            writes = services.Writes.Count;
            preview = (await actions.Preview("torrent-resume", HashA, Admin, CancellationToken.None)).Preview!;
            Check((await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Completed
                && services.Writes.Skip(writes).Select(w => w.Path).SequenceEqual(["/api/v2/torrents/start", "/api/v2/torrents/resume"])
                && services.AllPosts[^3].Path == "/api/v2/auth/login",
                "Resume must fall back to the 4.x endpoint.");

            // Changing permissions invalidates outstanding previews.
            preview = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!;
            actions.SetEnabled(["torrent-recheck"]);
            Check((await actions.Execute(preview.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Expired,
                "Previews must not survive a settings change.");
            actions.SetEnabled(["arr-search", "torrent-recheck"]);

            // Service failure is reported and audited.
            services.CommandFails = true;
            preview = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!;
            Check(await actions.Execute(preview.Token, Admin, CancellationToken.None) is (ActionOutcome.Failed, "service-unavailable")
                && actions.ReadAudit()[^1] is { Outcome: "failed", DiagnosticCode: "service-unavailable" }, "A refused command must be reported.");
            services.CommandFails = false;

            // Rate limit: at most 10 executions per minute.
            clock.Now += TimeSpan.FromMinutes(5);
            var results = new List<ActionOutcome>();
            for (var index = 0; index < 11; index++)
            {
                var token = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!.Token;
                results.Add((await actions.Execute(token, Admin, CancellationToken.None)).Outcome);
            }
            Check(results.Take(10).All(result => result == ActionOutcome.Completed) && results[10] == ActionOutcome.Busy,
                "Execution must be rate limited.");
            Check(actions.ReadAudit().Length <= GuardedActions.AuditLimit, "The audit log must stay bounded.");

            // No audit, no action.
            clock.Now += TimeSpan.FromMinutes(5);
            var auditPath = Path.Combine(PrivateMediaFiles.Root(temp.FullName), "actions-audit.json");
            File.Delete(auditPath);
            Directory.CreateDirectory(auditPath);
            writes = services.Writes.Count;
            preview = (await actions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Preview!;
            Check(await actions.Execute(preview.Token, Admin, CancellationToken.None) is (ActionOutcome.Failed, "audit-unavailable")
                && services.Writes.Count == writes, "An action that cannot be audited must not be sent.");
            Directory.Delete(auditPath);

            Check(!File.ReadAllText(Path.Combine(PrivateMediaFiles.Root(temp.FullName), "actions.json")).Contains("key"),
                "Action settings must not hold credentials.");
            // A preview while the first pipeline read is still in flight reports busy, not disabled.
            var blockedServices = new Services { Block = new TaskCompletionSource() };
            var blockedHttp = new IntegrationHttp(new HttpClient(blockedServices));
            var blockedPipeline = new PipelineService(temp.FullName, blockedHttp, clock);
            var blockedActions = new GuardedActions(temp.FullName, blockedPipeline, blockedHttp, clock);
            var inFlight = blockedPipeline.Read(false, CancellationToken.None);
            await blockedServices.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check((await blockedActions.Preview("arr-search", HashA, Admin, CancellationToken.None)).Outcome == ActionOutcome.Busy,
                "A preview during the first pipeline read must report busy.");
            blockedServices.Block.SetResult();
            await inFlight;

            await ImportAndRequests(temp, clock);
            await ParallelTitles();

            Console.WriteLine("Guarded actions: default off, preview-only, user-bound single-use expiring tokens, exact Sonarr/Radarr/qBittorrent requests, start→resume fallback, invalidation, failures, rate limit, audit-before-act, rejection-respecting import and Seerr approve/decline passed.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private const string RadarrCandidates = """
        [
          {"id":1,"path":"/downloads/Movie/movie.mkv","movie":{"id":77,"title":"x"},"quality":{"quality":{"id":7,"name":"Bluray-1080p"},"revision":{"version":1}},"languages":[{"id":1,"name":"English"}],"releaseGroup":"GRP","indexerFlags":0,"rejections":[]},
          {"id":2,"path":"/downloads/Movie/sample.mkv","movie":{"id":77},"quality":{"quality":{"id":7}},"languages":[],"rejections":[{"type":"permanent","reason":"Sample"}]},
          {"id":3,"path":"/downloads/Movie/extra.mkv","movie":{"id":77},"quality":{"quality":{"id":7}},"languages":[]},
          {"id":4,"path":"relative/path.mkv","movie":{"id":77},"quality":{"quality":{"id":7}},"rejections":[]},
          {"id":5,"path":"/downloads/Movie/unmapped.mkv","quality":{"quality":{"id":7}},"rejections":[]}
        ]
        """;

    private static async Task ImportAndRequests(DirectoryInfo temp, Clock clock)
    {
        var services = new Services { ManualImport = RadarrCandidates };
        var http = new IntegrationHttp(new HttpClient(services));
        var pipeline = new PipelineService(temp.FullName, http, clock);
        var actions = new GuardedActions(temp.FullName, pipeline, http, clock);
        clock.Now += TimeSpan.FromMinutes(10);

        // ---- Import: only files the Arr accepts with no rejection and a complete mapping ----
        Check((await actions.Preview("arr-import", HashB, Admin, CancellationToken.None)).Outcome == ActionOutcome.Disabled
            && services.ManualImportReads == 0, "A disabled import must not even read candidates.");
        actions.SetEnabled(["arr-import", "seerr-approve", "seerr-decline"]);
        Check((await actions.Preview("arr-import", HashA, Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable
            && (await actions.Preview("arr-import", "row:5", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable
            && services.ManualImportReads == 0, "Import applies only to hashed downloads whose import is blocked.");
        var (outcome, preview) = await actions.Preview("arr-import", HashB, Admin, CancellationToken.None);
        Check(outcome == ActionOutcome.Completed && preview is { Service: "radarr", Targets: 1 }
            && preview.Description == "Ask Radarr to import 1 of the 5 file(s) it found for this download, only files it accepts without any rejection, by copy or hardlink so the torrent keeps seeding. 1 file(s) Radarr rejected are left alone."
            && services.Writes.Count == 0, "Import preview: " + preview?.Description);
        Check((await actions.Execute(preview!.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Completed, "Import must run.");
        var command = JsonDocument.Parse(services.Writes.Single().Body).RootElement;
        Check(services.Writes.Single() is { Host: "radarr.example", Path: "/api/v3/command", ApiKey: "radarr-key" }
            && command.GetProperty("name").GetString() == "ManualImport" && command.GetProperty("importMode").GetString() == "copy"
            && command.GetProperty("files").GetArrayLength() == 1, "Wrong import command: " + services.Writes.Single().Body);
        var file = command.GetProperty("files")[0];
        Check(file.GetProperty("path").GetString() == "/downloads/Movie/movie.mkv" && file.GetProperty("movieId").GetInt32() == 77
            && file.GetProperty("downloadId").GetString() == HashB && file.GetProperty("quality").GetProperty("quality").GetProperty("id").GetInt32() == 7
            && file.GetProperty("languages")[0].GetProperty("id").GetInt32() == 1 && file.GetProperty("releaseGroup").GetString() == "GRP"
            && !file.TryGetProperty("seriesId", out _), "Wrong import file: " + file);
        Check(actions.ReadAudit()[^1] is { Action: "arr-import", Service: "radarr", Targets: 1, Outcome: "completed" }, "Import must be audited.");

        services.ManualImport = """[{"path":"/downloads/x.mkv","movie":{"id":77},"quality":{},"rejections":[{"reason":"Invalid season or episode"}]}]""";
        Check((await actions.Preview("arr-import", HashB, Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable,
            "When every file is rejected there is nothing to import (rejections are never overridden).");
        services.ManualImport = "{}";
        Check((await actions.Preview("arr-import", HashB, Admin, CancellationToken.None)).Outcome == ActionOutcome.NotApplicable, "Unknown shape.");

        // Sonarr mapping rules (planned directly): every episode id must be known.
        var sonarr = new IntegrationConnection(new("https://radarr.example/"), Authentication.ApiKey, null, "k");
        services.ManualImport = """
            [
              {"path":"/d/S01E01.mkv","series":{"id":5},"episodes":[{"id":101},{"id":102}],"quality":{"quality":{"id":3}},"languages":[],"releaseType":"multiEpisode","rejections":[]},
              {"path":"/d/S01E03.mkv","series":{"id":5},"episodes":[{"id":0}],"quality":{"quality":{"id":3}},"rejections":[]},
              {"path":"/d/S01E04.mkv","series":{"id":5},"episodes":[],"quality":{"quality":{"id":3}},"rejections":[]},
              {"path":"/d/S01E05.mkv","episodes":[{"id":105}],"quality":{"quality":{"id":3}},"rejections":[]}
            ]
            """;
        var plan = await actions.PlanImport(IntegrationId.Sonarr, sonarr, HashB, CancellationToken.None);
        var files = JsonDocument.Parse(plan!.Body).RootElement.GetProperty("files");
        Check(plan is { Candidates: 4, Files: 1, Rejected: 0 } && files[0].GetProperty("seriesId").GetInt32() == 5
            && files[0].GetProperty("episodeIds").EnumerateArray().Select(id => id.GetInt32()).SequenceEqual([101, 102])
            && files[0].GetProperty("releaseType").GetString() == "multiEpisode", "Sonarr import mapping: " + plan.Body);

        // ---- Seerr: pending list with titles, approve/decline of a still-pending request ----
        var settings = new MediaManagementSettings(temp.FullName);
        Check((await actions.Requests.ReadPending(CancellationToken.None)).Status == "disabled", "No Seerr connection, no list.");
        settings.SetIntegration("seerr", true, "https://seerr.example/", "apiKey", null, "seerr-key", false, 300, 10);
        services.SeerrList = """
            {"pageInfo":{"pages":1,"pageSize":20,"results":3,"page":1},"results":[
              {"id":41,"status":1,"type":"movie","is4k":false,"createdAt":"2026-12-08T10:00:00.000Z","media":{"tmdbId":603},"seasons":[],"requestedBy":{"displayName":"Kid","email":"private@example.com"}},
              {"id":42,"status":1,"type":"tv","is4k":true,"createdAt":"2026-12-09T10:00:00.000Z","media":{"tmdbId":1399},"seasons":[{"seasonNumber":2},{"seasonNumber":1},{"seasonNumber":2}],"requestedBy":{"displayName":"Parent"}},
              {"id":43,"status":2,"type":"movie","media":{"tmdbId":604}}
            ]}
            """;
        services.SeerrRequest41 = """{"id":41,"status":1,"type":"movie","is4k":false,"media":{"tmdbId":603},"seasons":[],"requestedBy":{"displayName":"Kid"}}""";
        var list = await actions.Requests.ReadPending(CancellationToken.None);
        Check(list is { Status: "read", Total: 3 } && list.Requests.Length == 2
            && list.Requests[0] is { Id: 41, Type: "movie", Title: "The Matrix", Year: 1999, RequestedBy: "Kid", Is4k: false }
            && list.Requests[1] is { Id: 42, Title: "Show Name", Year: 2011, Is4k: true } && list.Requests[1].Seasons.SequenceEqual([1, 2])
            && services.SeerrReads[0] == "/api/v1/request?take=20&skip=0&filter=pending&sort=added&sortDirection=asc"
            && !JsonSerializer.Serialize(list).Contains("private@example.com"),
            "Pending requests: " + JsonSerializer.Serialize(list));
        var reads = services.SeerrReads.Count;
        await actions.Requests.ReadPending(CancellationToken.None);
        Check(services.SeerrReads.Count == reads + 1, "Titles must be cached; only the list is read again.");

        (outcome, preview) = await actions.Preview("seerr-approve", "seerr:41", Admin, CancellationToken.None);
        Check(outcome == ActionOutcome.Completed && preview is { Service: "seerr", Key: "seerr:41", Title: "The Matrix (1999)", Targets: 1 }
            && preview.Description.StartsWith("Approve this movie request in Seerr. Seerr then sends it to Radarr") && services.Writes.Count == 1,
            "Seerr approve preview: " + preview?.Description);
        Check((await actions.Execute(preview!.Token, Admin, CancellationToken.None)).Outcome == ActionOutcome.Completed
            && services.Writes[^1] is { Host: "seerr.example", Path: "/api/v1/request/41/approve", ApiKey: "seerr-key", Body: "{}" },
            "Wrong Seerr approve request.");
        Check(actions.ReadAudit()[^1] is { Action: "seerr-approve", Service: "seerr", Key: "seerr:41", Outcome: "completed" }, "Seerr audit.");

        services.SeerrRequest41 = services.SeerrRequest41.Replace("\"status\":1", "\"status\":2");
        Check((await actions.Preview("seerr-decline", "seerr:41", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotFound
            && (await actions.Preview("seerr-decline", "seerr:99", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotFound
            && (await actions.Preview("seerr-decline", "seerr:-1", Admin, CancellationToken.None)).Outcome == ActionOutcome.NotFound
            && (await actions.Preview("seerr-decline", HashB, Admin, CancellationToken.None)).Outcome == ActionOutcome.NotFound,
            "Only requests that are still pending can be approved or declined.");
        services.SeerrRequest41 = services.SeerrRequest41.Replace("\"status\":2", "\"status\":1");
        services.TitleFails = true;
        (outcome, preview) = await actions.Preview("seerr-decline", "seerr:41", Admin, CancellationToken.None);
        Check(preview!.Title == "The Matrix (1999)" && preview.Description.StartsWith("Decline this movie request"), "Cached title is reused.");
        await actions.Execute(preview.Token, Admin, CancellationToken.None);
        Check(services.Writes[^1].Path == "/api/v1/request/41/decline", "Wrong Seerr decline request.");

        var fresh = new GuardedActions(temp.FullName, pipeline, http, clock);
        Check((await fresh.Requests.ReadPending(CancellationToken.None)).Requests[0].Title == "Movie (TMDB 603)",
            "A failed title lookup must fall back to the TMDB id.");
    }

    // 0.8.1.1: title lookups run at most SeerrRequests.TitleLookups at a time and keep Seerr's order.
    private static async Task ParallelTitles()
    {
        var handler = new SlowSeerr();
        var requests = new SeerrRequests(() => new IntegrationConnection(new("https://seerr.example/"), Authentication.ApiKey, null, "k"),
            new IntegrationHttp(new HttpClient(handler)));
        var view = await requests.ReadPending(CancellationToken.None);
        Check(view.Requests.Length == 12 && view.Requests.Select(request => request.Id).SequenceEqual(Enumerable.Range(1, 12))
            && view.Requests.All(request => request.Title == "Movie " + (request.Id + 100)),
            "Titles must stay in Seerr's order: " + string.Join(",", view.Requests.Select(request => request.Title)));
        Check(handler.MaxConcurrent is > 1 and <= 4 && SeerrRequests.TitleLookups == 4, "Title lookups ran " + handler.MaxConcurrent + " at a time.");
    }

    private sealed class SlowSeerr : HttpMessageHandler
    {
        private int _current;
        internal int MaxConcurrent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/request")
            {
                var rows = string.Join(",", Enumerable.Range(1, 12).Select(id => $$"""{"id":{{id}},"status":1,"type":"movie","media":{"tmdbId":{{id + 100}}} }"""));
                return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"pageInfo":{"results":12},"results":[{{rows}}]}""", Encoding.UTF8, "application/json") };
            }
            var now = Interlocked.Increment(ref _current);
            lock (this) MaxConcurrent = Math.Max(MaxConcurrent, now);
            await Task.Delay(40, cancellationToken);
            Interlocked.Decrement(ref _current);
            var tmdb = path["/api/v1/movie/".Length..];
            return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"title":"Movie {{tmdb}}"}""", Encoding.UTF8, "application/json") };
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Throws(Action action, string message)
    {
        try { action(); }
        catch (InvalidMediaSettingsException) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record Write(string Host, string Path, string? ApiKey, string Body, string? Cookie, string? Referer);

    private sealed class Services : HttpMessageHandler
    {
        internal List<Write> AllPosts { get; } = [];
        // Commands only: the qBittorrent session login is a POST that the read-only pipeline also performs.
        internal List<Write> Writes => AllPosts.Where(post => post.Path != "/api/v2/auth/login").ToList();
        internal bool StartMissing { get; set; }
        internal bool CommandFails { get; set; }
        internal string ManualImport { get; set; } = "[]";
        internal int ManualImportReads { get; set; }
        internal List<string> SeerrReads { get; } = [];
        internal bool TitleFails { get; set; }
        internal string SeerrList { get; set; } = "";
        internal string SeerrRequest41 { get; set; } = "";
        internal TaskCompletionSource? Block { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                AllPosts.Add(new(uri.Host, uri.AbsolutePath, request.Headers.TryGetValues("X-Api-Key", out var key) ? key.Single() : null, body,
                    request.Headers.TryGetValues("Cookie", out var cookie) ? cookie.Single() : null, request.Headers.Referrer?.AbsoluteUri));
                if (uri.AbsolutePath == "/api/v2/auth/login")
                {
                    var login = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Ok.") };
                    login.Headers.Add("Set-Cookie", "SID=fixture; HttpOnly");
                    return login;
                }
                if (StartMissing && uri.AbsolutePath == "/api/v2/torrents/start") return new(HttpStatusCode.NotFound);
                if (CommandFails && uri.AbsolutePath == "/api/v3/command") return new(HttpStatusCode.InternalServerError);
                return new(HttpStatusCode.OK) { Content = new StringContent(uri.AbsolutePath == "/api/v3/command" ? """{"id":1}""" : "") };
            }
            Check(request.Method == HttpMethod.Get, "Unexpected method.");
            if (Block is { } block)
            {
                Entered.TrySetResult();
                await block.Task.WaitAsync(cancellationToken);
            }
            if (uri.AbsolutePath == "/api/v3/manualimport")
            {
                Check(uri.Query == "?downloadId=" + HashB + "&filterExistingFiles=true", "Manual import must be scoped to the download.");
                ManualImportReads++;
                return new(HttpStatusCode.OK) { Content = new StringContent(ManualImport, Encoding.UTF8, "application/json") };
            }
            if (uri.Host == "seerr.example")
            {
                SeerrReads.Add(uri.PathAndQuery);
                var seerr = uri.AbsolutePath switch
                {
                    "/api/v1/request" => SeerrList,
                    "/api/v1/request/41" => SeerrRequest41,
                    "/api/v1/movie/603" => TitleFails ? null : """{"id":603,"title":"The Matrix","releaseDate":"1999-03-31"}""",
                    "/api/v1/tv/1399" => """{"id":1399,"name":"Show\u0007 Name","firstAirDate":"2011-04-17"}""",
                    _ => null
                };
                return seerr is null ? new(HttpStatusCode.NotFound)
                    : new(HttpStatusCode.OK) { Content = new StringContent(seerr, Encoding.UTF8, "application/json") };
            }
            var json = uri.Host switch
            {
                "sonarr.example" => $$"""{"totalRecords":3,"records":[{"id":1,"downloadId":"{{HashA}}","episodeId":12,"title":"Pack","status":"warning","trackedDownloadStatus":"ok","trackedDownloadState":"downloading","errorMessage":"qBittorrent is reporting missing files"},{"id":2,"downloadId":"{{HashA}}","episodeId":11,"title":"Pack","status":"queued","trackedDownloadStatus":"ok","trackedDownloadState":"downloading"},{"id":5,"title":"No hash","status":"completed","trackedDownloadStatus":"warning","trackedDownloadState":"importBlocked"}]}""",
                "radarr.example" => $$"""{"totalRecords":1,"records":[{"id":3,"downloadId":"{{HashB}}","movieId":77,"title":"Movie","status":"completed","trackedDownloadStatus":"warning","trackedDownloadState":"importBlocked"}]}""",
                _ => $$"""[{"hash":"{{HashA}}","state":"pausedDL","progress":0.1,"dlspeed":0}]"""
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
