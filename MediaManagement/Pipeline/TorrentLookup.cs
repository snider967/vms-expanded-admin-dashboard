using System.Globalization;
using System.Text.Json;
using static Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters.AdapterJson;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Looks up qBittorrent state for known info-hashes. GET only, apart from the session login that the
// existing qBittorrent adapter already performs. Never reads trackers, peers, paths or file lists.
internal sealed class TorrentLookup(IntegrationHttp http)
{
    internal const int HashesPerRequest = 50;
    private const int ResponseLimit = 1024 * 1024;

    internal sealed record Result(IReadOnlyDictionary<string, TorrentDetail> Torrents, string? DiagnosticCode);

    internal async Task<Result> Read(IntegrationConnection connection, IReadOnlyCollection<string> hashes, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, TorrentDetail>(StringComparer.Ordinal);
        var wanted = hashes.Select(ArrQueuePipeline.Hash).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0) return new(found, null);
        string? session = null;
        try
        {
            if (connection.Authentication == Authentication.Session)
                session = await http.LoginQBittorrent(connection, cancellationToken);
            foreach (var chunk in wanted.Chunk(HashesPerRequest))
            {
                using var document = await http.ReadJson(connection, "api/v2/torrents/info?hashes=" + string.Join("%7C", chunk),
                    ResponseLimit, cancellationToken, session: session);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return new(found, "invalid-response");
                foreach (var torrent in document.RootElement.EnumerateArray())
                {
                    if (ArrQueuePipeline.Hash(Text(torrent, "hash")) is not { } hash || !chunk.Contains(hash)) continue;
                    found[hash] = new(Text(torrent, "state") is { Length: > 0 and <= 40 } state && state.All(char.IsAsciiLetter) ? state : "unknown",
                        Number(torrent, "progress") is { } progress ? Math.Clamp(progress, 0, 1) : 0,
                        (long)(Number(torrent, "dlspeed") is { } speed && speed >= 0 ? speed : 0),
                        Number(torrent, "num_seeds") is { } seeds && seeds is >= 0 and < int.MaxValue ? (int)seeds : null,
                        // qBittorrent reports 8640000 (100 days) for "unknown".
                        Number(torrent, "eta") is { } eta && eta is >= 0 and < 8640000 ? (long)eta : null);
                }
            }
            return new(found, null);
        }
        catch (IntegrationReadException e)
        {
            return new(found, ArrQueuePipeline.Diagnostic(e.Failure == ReadFailure.Authorization && session is null
                ? ReadFailure.Authentication : e.Failure));
        }
    }

    private static double? Number(JsonElement row, string key) =>
        Property(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;
}
