using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters;

internal static class QBittorrentAdapterTests
{
    internal static async Task Run()
    {
        using var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        var adapter = new QBittorrentAdapter(new(http));
        var uri = new Uri("https://downloads.example/qbt/");
        var result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.ApplicationVersion == "v5.1.0" && result.ApiVersion == "2.11.4"
            && result.Access == AccessStatus.Authenticated && fixture.Logins == 1, "Session or versions were not verified.");
        Check(result.Capabilities.SelectMany(cap => cap.Metrics).Any(metric => metric is { Name: "sampleLongestDownloadEtaSeconds", Value: 60 })
            && !JsonSerializer.Serialize(result).Contains("sensitive-tracker"), "Missing transfer metrics or exposed tracker data.");

        fixture.Bearer = true;
        fixture.UnknownState = true;
        result = await adapter.ObserveAsync(new(uri, Authentication.Bearer, null, "mock-bearer"), CancellationToken.None);
        Check(fixture.Logins == 1 && result.Compatibility == Compatibility.Partial
            && result.Capabilities.Any(cap => cap is { Key: "transferRates", Status: CapabilityStatus.Available }),
            "An unknown torrent state affected rates or triggered an unexpected login.");

        fixture.Denied = true;
        fixture.Bearer = false;
        result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.Access == AccessStatus.AuthenticationFailed && fixture.Logins == 2, "Failed login was not isolated.");

        // qBittorrent 5.2+: 204 without a body and a port-suffixed cookie; 401 for rejected credentials.
        fixture.Denied = false;
        fixture.Modern = true;
        fixture.UnknownState = false;
        result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.Access == AccessStatus.Authenticated && fixture.Logins == 3
            && result.Capabilities.All(cap => cap.Status == CapabilityStatus.Available), "qBittorrent 5.2 login (204, QBT_SID_8080) was not accepted.");
        fixture.Denied = true;
        result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.Access == AccessStatus.AuthenticationFailed, "A 401 login must be reported as rejected credentials.");
        fixture.Denied = false;
        fixture.ModernBody = "Ok.";
        result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.Access == AccessStatus.AuthenticationFailed, "A 204 login must not carry a body.");
        fixture.ModernBody = "";
        fixture.Modern = false;
        fixture.LegacyBody = "Fails.";
        result = await adapter.ObserveAsync(new(uri, Authentication.Session, "mock-user", "mock-password"), CancellationToken.None);
        Check(result.Access == AccessStatus.AuthenticationFailed, "A legacy 'Fails.' login must be rejected.");
        fixture.LegacyBody = "Ok.";

        Check(IntegrationHttp.SessionCookieName("SID=abc") == "SID" && IntegrationHttp.SessionCookieName("QBT_SID_8080=abc") == "QBT_SID_8080"
            && IntegrationHttp.SessionCookieName("QBT_SID_=abc") is null && IntegrationHttp.SessionCookieName("QBT_SID_80a0=abc") is null
            && IntegrationHttp.SessionCookieName("XSID=abc") is null && IntegrationHttp.SessionCookieName("SID") is null
            && IntegrationHttp.SessionCookieName("QBT_SID_1234567=abc") is null, "Session cookie names are not validated strictly.");
        Console.WriteLine("qBittorrent mock session (5.1 and 5.2 login formats) and bearer credentials, sampled transfer metrics and tracker redaction passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        internal int Logins { get; private set; }
        internal bool Bearer { get; set; }
        internal bool UnknownState { get; set; }
        internal bool Denied { get; set; }
        internal bool Modern { get; set; }
        internal string ModernBody { get; set; } = "";
        internal string LegacyBody { get; set; } = "Ok.";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Check(uri.Host == "downloads.example" && uri.AbsolutePath.StartsWith("/qbt/api/v2/", StringComparison.Ordinal),
                "qBittorrent request left its endpoint scope.");
            var endpoint = uri.AbsolutePath["/qbt/api/v2/".Length..];
            if (endpoint == "auth/login")
            {
                Logins++;
                Check(!Bearer && request.Method == HttpMethod.Post && request.Headers.Referrer?.Host == "downloads.example"
                    && await request.Content!.ReadAsStringAsync(cancellationToken) == "username=mock-user&password=mock-password",
                    "Unexpected authentication exchange.");
                if (Modern)
                {
                    var modern = new HttpResponseMessage(Denied ? HttpStatusCode.Unauthorized : HttpStatusCode.NoContent)
                    {
                        Content = new StringContent(Denied ? "Unauthorized" : ModernBody)
                    };
                    if (!Denied) modern.Headers.TryAddWithoutValidation("Set-Cookie", "QBT_SID_8080=mock-session; HttpOnly; path=/");
                    return modern;
                }
                var login = new HttpResponseMessage(Denied ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                {
                    Content = new StringContent(LegacyBody)
                };
                login.Headers.TryAddWithoutValidation("Set-Cookie", "SID=mock-session; HttpOnly; Secure");
                return login;
            }

            Check(request.Method == HttpMethod.Get && (Bearer
                ? request.Headers.Authorization?.ToString() == "Bearer mock-bearer" && !request.Headers.Contains("Cookie")
                : request.Headers.GetValues("Cookie").Single() == (Modern ? "QBT_SID_8080=mock-session" : "SID=mock-session")),
                "Incorrect download API authorization.");
            var body = endpoint switch
            {
                "app/version" => "v5.1.0",
                "app/webapiVersion" => "2.11.4",
                "transfer/info" => """{"dl_info_speed":100,"up_info_speed":200}""",
                "torrents/info" when uri.Query == "?limit=50" => UnknownState ? """[{"state":"future"}]"""
                    : """[{"state":"downloading","eta":60,"progress":0.7,"tracker":"sensitive-tracker"},{"state":"stalledDL"}]""",
                _ => throw new InvalidOperationException("Unexpected qBittorrent request.")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
