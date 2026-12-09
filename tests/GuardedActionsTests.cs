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
            Check(actions.ReadSettings() is { Enabled.Length: 0, Available.Length: 3 }, "Actions must default to off.");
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

            Console.WriteLine("Guarded actions: default off, preview-only, user-bound single-use expiring tokens, exact Sonarr/Radarr/qBittorrent requests, start→resume fallback, invalidation, failures, rate limit and audit-before-act passed.");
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
