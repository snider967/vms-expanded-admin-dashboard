using System.Net.Http.Json;
using System.Security.Cryptography;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions;

// The first write capability. Each action is off until an administrator enables it, works only on a
// download currently listed in the pipeline, needs a preview whose single-use token expires after two
// minutes, runs one at a time, and is recorded in a private audit log. None deletes or removes anything.
internal enum GuardedAction { ArrSearch, TorrentRecheck, TorrentResume }

internal enum ActionOutcome { Completed, Disabled, NotFound, NotApplicable, Expired, Busy, Failed }

internal sealed record ActionPreview(string Action, string Service, string Key, string Title, string Description,
    int Targets, string Token, DateTimeOffset ExpiresAt);

internal sealed record AuditEntry(DateTimeOffset At, string User, string Action, string Service, string Key, int Targets,
    string Outcome, string? DiagnosticCode);

internal sealed class GuardedActions
{
    internal static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(2);
    internal const int MaximumPending = 20;
    internal const int RateLimitPerMinute = 10;
    internal const int AuditLimit = 200;
    private const string SettingsName = "actions.json";
    private const string AuditName = "actions-audit.json";
    private static readonly object FileGate = new();

    private readonly string _directory;
    private readonly MediaManagementSettings _connections;
    private readonly PipelineService _pipeline;
    private readonly IntegrationHttp _http;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _recent = new();

    private sealed record Pending(GuardedAction Action, IntegrationId Service, string Key, string User, int[] ItemIds,
        DateTimeOffset ExpiresAt);
    private sealed record SavedSettings(int Version, string[] Enabled);
    private sealed record SavedAudit(int Version, AuditEntry[] Entries);

    internal sealed record SettingsView(string[] Enabled, string[] Available);

    internal GuardedActions(string dataPath, PipelineService pipeline, IntegrationHttp http, TimeProvider clock)
    {
        _directory = PrivateMediaFiles.Root(dataPath);
        _connections = new(dataPath);
        _pipeline = pipeline;
        _http = http;
        _clock = clock;
    }

    internal static string Name(GuardedAction action) => action switch
    {
        GuardedAction.ArrSearch => "arr-search",
        GuardedAction.TorrentRecheck => "torrent-recheck",
        _ => "torrent-resume"
    };

    internal static GuardedAction? Parse(string? name) =>
        Enum.GetValues<GuardedAction>().Select(action => (GuardedAction?)action).FirstOrDefault(action => Name(action!.Value) == name);

    internal SettingsView ReadSettings()
    {
        lock (FileGate) return View(ReadEnabled());
    }

    internal SettingsView SetEnabled(string[] names)
    {
        var parsed = names.Select(Parse).ToArray();
        if (names.Length > 8 || parsed.Any(action => action is null)) throw new InvalidMediaSettingsException("Unknown action.");
        var enabled = parsed.Select(action => Name(action!.Value)).Distinct().Order(StringComparer.Ordinal).ToArray();
        lock (FileGate) PrivateJson.Write(_directory, SettingsName, new SavedSettings(1, enabled), 4096);
        lock (_gate) _pending.Clear(); // Changing permissions invalidates outstanding previews.
        return View(enabled);
    }

    internal async Task<(ActionOutcome Outcome, ActionPreview? Preview)> Preview(string actionName, string key, string user,
        CancellationToken cancellationToken)
    {
        if (Parse(actionName) is not { } action || !IsEnabled(action)) return (ActionOutcome.Disabled, null);
        var (outcome, view) = await _pipeline.Read(false, cancellationToken);
        if (outcome == PipelineReadOutcome.Busy && view is null) return (ActionOutcome.Busy, null);
        if (outcome == PipelineReadOutcome.Disabled || view is null) return (ActionOutcome.Disabled, null);
        if (view.Downloads.FirstOrDefault(download => download.Key == key) is not { } download) return (ActionOutcome.NotFound, null);

        var configured = _connections.ReadPollingConfiguration().Targets.Select(target => target.Id).ToHashSet();
        var service = IntegrationRegistry.Resolve(download.Service).Id;
        var hash = ArrQueuePipeline.Hash(download.Key);
        (IntegrationId Target, int Count, string Description)? plan = action switch
        {
            GuardedAction.ArrSearch when download.ItemIds is { Length: > 0 } ids && configured.Contains(service) =>
                (service, ids.Length, service == IntegrationId.Sonarr
                    ? $"Ask Sonarr to search again for {ids.Length} episode(s) in this download."
                    : $"Ask Radarr to search again for {ids.Length} movie(s) in this download."),
            GuardedAction.TorrentRecheck when hash is not null && configured.Contains(IntegrationId.QBittorrent) =>
                (IntegrationId.QBittorrent, 1, "Ask qBittorrent to recheck this torrent's data on disk. Downloading pauses while it checks."),
            GuardedAction.TorrentResume when hash is not null && configured.Contains(IntegrationId.QBittorrent) =>
                (IntegrationId.QBittorrent, 1, "Ask qBittorrent to resume (start) this torrent."),
            _ => null
        };
        if (plan is not { } chosen) return (ActionOutcome.NotApplicable, null);

        var now = _clock.GetUtcNow();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        lock (_gate)
        {
            foreach (var expired in _pending.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                _pending.Remove(expired);
            if (_pending.Count >= MaximumPending) return (ActionOutcome.Busy, null);
            _pending[token] = new(action, chosen.Target, download.Key, user,
                action == GuardedAction.ArrSearch ? download.ItemIds! : [], now + TokenLifetime);
        }
        return (ActionOutcome.Completed, new(Name(action), IntegrationRegistry.Resolve(chosen.Target.ToString()).Key, download.Key,
            download.Title, chosen.Description, chosen.Count, token, now + TokenLifetime));
    }

    internal async Task<(ActionOutcome Outcome, string? DiagnosticCode)> Execute(string token, string user, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        Pending? pending;
        lock (_gate)
        {
            // Single use: the token is consumed even if the action is later refused.
            if (!_pending.Remove(token, out pending) || pending.User != user) return (ActionOutcome.Expired, null);
            if (pending.ExpiresAt <= now) return (ActionOutcome.Expired, null);
            while (_recent.TryPeek(out var at) && now - at >= TimeSpan.FromMinutes(1)) _recent.Dequeue();
            if (_recent.Count >= RateLimitPerMinute) return (ActionOutcome.Busy, null);
        }
        if (!IsEnabled(pending.Action)) return (ActionOutcome.Disabled, null);
        if (!await _running.WaitAsync(0, cancellationToken)) return (ActionOutcome.Busy, null);
        try
        {
            lock (_gate) _recent.Enqueue(now);
            var service = IntegrationRegistry.Resolve(pending.Service.ToString()).Key;
            var targets = pending.Action == GuardedAction.ArrSearch ? pending.ItemIds.Length : 1;
            AuditEntry Entry(string result, string? code) => new(now, user, Name(pending.Action), service, pending.Key, targets, result, code);
            // Record the attempt first: an action that cannot be audited is not sent.
            try { Audit(Entry("attempted", null)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                return (ActionOutcome.Failed, "audit-unavailable");
            }

            var connection = _connections.GetEnabledConnection(pending.Service);
            string? diagnostic;
            if (connection is null) diagnostic = "service-not-enabled";
            else
            {
                try
                {
                    await Send(pending, connection, cancellationToken);
                    diagnostic = null;
                }
                catch (IntegrationReadException e) { diagnostic = ArrQueuePipeline.Diagnostic(e.Failure); }
            }
            var outcome = diagnostic is null ? ActionOutcome.Completed : ActionOutcome.Failed;
            try { Audit(Entry(outcome == ActionOutcome.Completed ? "completed" : "failed", diagnostic)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                // The attempt is already recorded; report the service result.
            }
            return (outcome, diagnostic);
        }
        finally
        {
            _running.Release();
        }
    }

    internal AuditEntry[] ReadAudit()
    {
        lock (FileGate) return PrivateJson.Read<SavedAudit>(_directory, AuditName, 256 * 1024)?.Entries ?? [];
    }

    private async Task Send(Pending pending, IntegrationConnection connection, CancellationToken cancellationToken)
    {
        switch (pending.Action)
        {
            case GuardedAction.ArrSearch:
                object command = pending.Service == IntegrationId.Sonarr
                    ? new { name = "EpisodeSearch", episodeIds = pending.ItemIds }
                    : new { name = "MoviesSearch", movieIds = pending.ItemIds };
                await _http.SendCommand(connection, "api/v3/command", JsonContent.Create(command), cancellationToken);
                break;
            default:
                var session = connection.Authentication == Authentication.Session
                    ? await _http.LoginQBittorrent(connection, cancellationToken) : null;
                FormUrlEncodedContent Form() => new(new Dictionary<string, string> { ["hashes"] = pending.Key });
                if (pending.Action == GuardedAction.TorrentRecheck)
                {
                    await _http.SendCommand(connection, "api/v2/torrents/recheck", Form(), cancellationToken, session);
                    break;
                }
                // qBittorrent 5 renamed resume to start; fall back for 4.x.
                try { await _http.SendCommand(connection, "api/v2/torrents/start", Form(), cancellationToken, session); }
                catch (IntegrationReadException e) when (e.Failure == ReadFailure.MissingEndpoint)
                {
                    await _http.SendCommand(connection, "api/v2/torrents/resume", Form(), cancellationToken, session);
                }
                break;
        }
    }

    private void Audit(AuditEntry entry)
    {
        lock (FileGate)
        {
            var entries = PrivateJson.Read<SavedAudit>(_directory, AuditName, 256 * 1024)?.Entries ?? [];
            PrivateJson.Write(_directory, AuditName, new SavedAudit(1, [.. entries.TakeLast(AuditLimit - 1), entry]), 256 * 1024);
        }
    }

    private bool IsEnabled(GuardedAction action)
    {
        lock (FileGate) return ReadEnabled().Contains(Name(action));
    }

    private string[] ReadEnabled() => PrivateJson.Read<SavedSettings>(_directory, SettingsName, 4096) is { Version: 1, Enabled: { } names }
        ? names.Where(name => Parse(name) is not null).ToArray() : [];

    private static SettingsView View(string[] enabled) =>
        new(enabled, Enum.GetValues<GuardedAction>().Select(Name).ToArray());
}
