using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters.AdapterJson;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Looks up qBittorrent state for known info-hashes. GET only, apart from the session login that the
// existing qBittorrent adapter already performs. Never reads trackers, peers, paths or file lists.
//
// Logins are rationed (0.8.1.1): a working session is reused for SessionReuse, and after qBittorrent
// rejects a login no further login is attempted with the same credentials for RejectionBackoff.
// qBittorrent bans the client address after 5 failed logins by default, which would also lock out
// this server's other qBittorrent helpers.
internal sealed class TorrentLookup(IntegrationHttp http, TimeProvider? clock = null)
{
    internal const int HashesPerRequest = 50;
    private const int ResponseLimit = 1024 * 1024;
    internal static readonly TimeSpan SessionReuse = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan RejectionBackoff = TimeSpan.FromMinutes(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private (string Key, string Session, DateTimeOffset Until)? _session;
    private (string Key, DateTimeOffset Until)? _rejected;

    internal sealed record Result(IReadOnlyDictionary<string, TorrentDetail> Torrents, string? DiagnosticCode);

    internal async Task<Result> Read(IntegrationConnection connection, IReadOnlyCollection<string> hashes, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, TorrentDetail>(StringComparer.Ordinal);
        var wanted = hashes.Select(ArrQueuePipeline.Hash).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0) return new(found, null);
        var key = CredentialKey(connection);
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_rejected is { } rejected && rejected.Key == key && now < rejected.Until)
                return new(found, ArrQueuePipeline.Diagnostic(ReadFailure.Authentication));
        }
        string? session = null;
        var fresh = false;
        try
        {
            if (connection.Authentication == Authentication.Session)
                (session, fresh) = await Session(connection, key, now, cancellationToken);
            try
            {
                await ReadAll(connection, wanted, session, found, cancellationToken);
            }
            catch (IntegrationReadException e) when (!fresh && session is not null
                && e.Failure is ReadFailure.Authorization or ReadFailure.Authentication)
            {
                // The reused session expired; log in once more.
                lock (_gate) _session = null;
                (session, fresh) = await Session(connection, key, now, cancellationToken);
                found.Clear();
                await ReadAll(connection, wanted, session, found, cancellationToken);
            }
            return new(found, null);
        }
        catch (InvalidDataException)
        {
            return new(found, "invalid-response");
        }
        catch (IntegrationReadException e)
        {
            return new(found, ArrQueuePipeline.Diagnostic(e.Failure == ReadFailure.Authorization && session is null
                ? ReadFailure.Authentication : e.Failure));
        }
    }

    private async Task<(string Session, bool Fresh)> Session(IntegrationConnection connection, string key, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_session is { } cached && cached.Key == key && now < cached.Until) return (cached.Session, false);
        }
        try
        {
            var session = await http.LoginQBittorrent(connection, cancellationToken);
            lock (_gate)
            {
                _session = (key, session, now + SessionReuse);
                _rejected = null;
            }
            return (session, true);
        }
        catch (IntegrationReadException e) when (e.Failure is ReadFailure.Authentication or ReadFailure.Authorization)
        {
            lock (_gate)
            {
                _rejected = (key, now + RejectionBackoff);
                _session = null;
            }
            throw;
        }
    }

    private async Task ReadAll(IntegrationConnection connection, string[] wanted, string? session,
        Dictionary<string, TorrentDetail> found, CancellationToken cancellationToken)
    {
        foreach (var chunk in wanted.Chunk(HashesPerRequest))
        {
            using var document = await http.ReadJson(connection, "api/v2/torrents/info?hashes=" + string.Join("%7C", chunk),
                ResponseLimit, cancellationToken, session: session);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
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
    }

    // Identifies the credential without keeping it: a changed address, user or password starts afresh.
    private static string CredentialKey(IntegrationConnection connection) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(connection.BaseUri.AbsoluteUri + "\n" + connection.Authentication + "\n" + connection.Username + "\n" + connection.Credential)));

    private static double? Number(JsonElement row, string key) =>
        Property(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;
}
