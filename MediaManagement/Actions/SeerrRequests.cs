using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;
using static Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters.AdapterJson;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions;

// Seerr requests waiting for approval, for the guarded approve/decline actions. GET only. Seerr's request
// list has no titles, so each title is looked up by TMDB id through Seerr (cached in memory). Only what an
// administrator needs to decide is kept: title, year, seasons, 4K, requester display name and date.
internal sealed record PendingRequest(int Id, string Type, string Title, int? Year, int[] Seasons, bool Is4k,
    string? RequestedBy, DateTimeOffset? RequestedAt);

internal sealed record RequestsView(string Status, string? DiagnosticCode, int Total, PendingRequest[] Requests);

internal sealed class SeerrRequests(Func<IntegrationConnection?> connection, IntegrationHttp http)
{
    internal const int Take = 20;
    internal const int PendingStatus = 1; // MediaRequestStatus.PENDING
    private const int ListLimit = 1024 * 1024;
    private const int DetailLimit = 512 * 1024;
    private const int MaximumCachedTitles = 500;
    internal const int TitleLookups = 4;
    private readonly ConcurrentDictionary<string, (string Title, int? Year)> _titles = new(StringComparer.Ordinal);

    internal async Task<RequestsView> ReadPending(CancellationToken cancellationToken)
    {
        if (connection() is not { } seerr) return new("disabled", null, 0, []);
        JsonDocument document;
        try
        {
            document = await http.ReadJson(seerr,
                $"api/v1/request?take={Take}&skip=0&filter=pending&sort=added&sortDirection=asc", ListLimit, cancellationToken);
        }
        catch (IntegrationReadException e)
        {
            return new("unavailable", ArrQueuePipeline.Diagnostic(e.Failure), 0, []);
        }

        using (document)
        {
            var root = document.RootElement;
            if (Property(root, "results") is not { ValueKind: JsonValueKind.Array } results
                || Count(Property(root, "pageInfo"), "results") is not { } total)
                return new("unavailable", "invalid-response", 0, []);
            // Seerr applies the filter, but a request that is not pending must never be offered for approval.
            var pending = results.EnumerateArray().Take(Take)
                .Where(row => Count(row, "status") == PendingStatus).Select(Parse).OfType<PendingRequest>().ToArray();
            // Title lookups go through Seerr to TMDB; run a few at a time so a cold cache stays well inside
            // the page's wait, and keep Seerr's order.
            using var limit = new SemaphoreSlim(TitleLookups);
            var requests = await Task.WhenAll(pending.Select(async request =>
            {
                await limit.WaitAsync(cancellationToken);
                try { return await WithTitle(seerr, request, cancellationToken); }
                finally { limit.Release(); }
            }));
            return new("read", null, total, requests);
        }
    }

    // A fresh read of one request; null unless it exists and is still pending.
    internal async Task<PendingRequest?> ReadPendingRequest(int id, CancellationToken cancellationToken)
    {
        if (id <= 0 || connection() is not { } seerr) return null;
        try
        {
            using var document = await http.ReadJson(seerr,
                "api/v1/request/" + id.ToString(CultureInfo.InvariantCulture), DetailLimit, cancellationToken);
            var root = document.RootElement;
            return Parse(root) is { } parsed && parsed.Id == id && Count(root, "status") == PendingStatus
                ? await WithTitle(seerr, parsed, cancellationToken) : null;
        }
        catch (IntegrationReadException e) when (e.Failure is ReadFailure.MissingEndpoint)
        {
            return null; // Seerr answers 404 for unknown requests
        }
    }

    internal static string Key(int id) => "seerr:" + id.ToString(CultureInfo.InvariantCulture);

    internal static int? IdFromKey(string key) =>
        key.StartsWith("seerr:", StringComparison.Ordinal) && int.TryParse(key.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id > 0 ? id : null;

    private static PendingRequest? Parse(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || Count(row, "id") is not { } id || id <= 0) return null;
        var type = Text(row, "type");
        var tmdb = Count(Property(row, "media"), "tmdbId");
        if (type is not ("movie" or "tv") || tmdb is not > 0) return null;
        var seasons = Property(row, "seasons") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(season => Count(season, "seasonNumber")).OfType<int>().Where(number => number >= 0)
                .Distinct().Order().Take(100).ToArray()
            : [];
        var requester = ArrQueuePipeline.Clean(Text(Property(row, "requestedBy"), "displayName"));
        if (requester is { Length: > 60 }) requester = requester[..60];
        var created = DateTimeOffset.TryParse(Text(row, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at : (DateTimeOffset?)null;
        // Title is filled in by WithTitle; keep the TMDB id in it until then.
        return new(id, type, "tmdb:" + tmdb.Value.ToString(CultureInfo.InvariantCulture), null, seasons,
            Property(row, "is4k").ValueKind == JsonValueKind.True, requester, created);
    }

    private async Task<PendingRequest> WithTitle(IntegrationConnection connection, PendingRequest request, CancellationToken cancellationToken)
    {
        var tmdb = request.Title["tmdb:".Length..];
        var cacheKey = request.Type + ":" + tmdb;
        if (!_titles.TryGetValue(cacheKey, out var found))
        {
            try
            {
                using var document = await http.ReadJson(connection, "api/v1/" + request.Type + "/" + tmdb, DetailLimit, cancellationToken);
                var root = document.RootElement;
                var title = ArrQueuePipeline.Clean(Text(root, request.Type == "movie" ? "title" : "name"));
                var date = Text(root, request.Type == "movie" ? "releaseDate" : "firstAirDate");
                int? year = date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed : null;
                if (title is not null)
                {
                    found = (title, year);
                    if (_titles.Count >= MaximumCachedTitles) _titles.Clear();
                    _titles[cacheKey] = found;
                }
            }
            catch (IntegrationReadException)
            {
                // Seerr could not reach TMDB: show the id rather than failing the list.
            }
        }
        return found.Title is null
            ? request with { Title = (request.Type == "movie" ? "Movie" : "Series") + " (TMDB " + tmdb + ")" }
            : request with { Title = found.Title, Year = found.Year };
    }
}
