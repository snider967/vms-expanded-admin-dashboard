namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;

internal enum IntegrationId { Sonarr, Radarr, Bazarr, Prowlarr, Seerr, QBittorrent, Gluetun }
internal enum Authentication { ApiKey, Session, Bearer, Basic }
internal enum Connectivity { Unknown, Reachable, Unreachable, TimedOut, RateLimited }
internal enum AccessStatus { Unknown, Authenticated, AuthenticationFailed, AuthorizationFailed }
internal enum Compatibility { Unknown, Tested, ApparentlyCompatible, Partial, Unsupported, SuspectedIncompatibility, Incompatible }
internal enum CapabilityStatus { Pending, Available, Degraded, Unsupported, Unavailable, Incompatible }
internal enum ServiceHealth { Unknown, Healthy, Degraded }

internal sealed record IntegrationDefinition(
    IntegrationId Id, string DisplayName, Authentication[] AuthenticationModes, string[] Capabilities)
{
    internal string Key => Id.ToString().ToLowerInvariant();
}

internal static class IntegrationRegistry
{
    internal static IReadOnlyList<IntegrationDefinition> Definitions { get; } = Array.AsReadOnly<IntegrationDefinition>(
    [
        new(IntegrationId.Sonarr, "Sonarr", [Authentication.ApiKey], ["health", "series", "missingEpisodes", "queue"]),
        new(IntegrationId.Radarr, "Radarr", [Authentication.ApiKey], ["health", "movies", "missingMovies", "queue"]),
        new(IntegrationId.Bazarr, "Bazarr", [Authentication.ApiKey], ["health", "subtitles", "providers", "activity"]),
        new(IntegrationId.Prowlarr, "Prowlarr", [Authentication.ApiKey], ["health", "indexers", "indexerStatus", "statistics", "applications"]),
        new(IntegrationId.Seerr, "Seerr", [Authentication.ApiKey], ["health", "requests", "requestFailures"]),
        new(IntegrationId.QBittorrent, "qBittorrent", [Authentication.Session, Authentication.Bearer], ["transfers", "transferRates"]),
        new(IntegrationId.Gluetun, "Gluetun", [Authentication.ApiKey, Authentication.Basic], ["vpnStatus", "publicIp"])
    ]);

    internal static IntegrationDefinition Resolve(string key) => Definitions.FirstOrDefault(
        definition => string.Equals(definition.Key, key, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidMediaSettingsException("Unknown integration.");
}

// Versions whose every capability was read successfully against a real service. Matching is by
// major.minor so patch releases inherit the result; anything else stays "apparently compatible".
// Live validation 2026-12-09: Sonarr 4.0.20.3014, Radarr 6.4.4.10685, Bazarr 1.6.2, Prowlarr 2.5.2.5491.
internal static class TestedVersions
{
    private static readonly IReadOnlyDictionary<IntegrationId, string[]> Prefixes = new Dictionary<IntegrationId, string[]>
    {
        [IntegrationId.Sonarr] = ["4.0."],
        [IntegrationId.Radarr] = ["6.4."],
        [IntegrationId.Bazarr] = ["1.6."],
        [IntegrationId.Prowlarr] = ["2.5."],
        [IntegrationId.Seerr] = ["3.4."],
        [IntegrationId.QBittorrent] = ["5.2."]
    };

    internal static bool IsTested(IntegrationId id, string? version) =>
        version is not null && Prefixes.TryGetValue(id, out var prefixes)
        && prefixes.Any(prefix => version.TrimStart('v', 'V').StartsWith(prefix, StringComparison.Ordinal));
}

// Adapter output contains only explicitly selected observations. Never include raw payloads or exceptions.
internal sealed record IntegrationMetric(string Name, double Value);
internal sealed record CapabilityObservation(
    string Key, CapabilityStatus Status, IReadOnlyList<IntegrationMetric> Metrics, string? DiagnosticCode = null);
internal sealed record IntegrationObservation(
    IntegrationId Id, DateTimeOffset ObservedAt, Connectivity Connectivity, AccessStatus Access,
    Compatibility Compatibility, ServiceHealth Health, string? ApplicationVersion, string? ApiVersion,
    IReadOnlyList<CapabilityObservation> Capabilities, string? DiagnosticCode = null, TimeSpan? RetryAfter = null);

internal interface IReadOnlyIntegrationAdapter
{
    IntegrationId Id { get; }

    Task<IntegrationObservation> ObserveAsync(IntegrationConnection connection, CancellationToken cancellationToken);
}

internal sealed class IntegrationConnection(Uri baseUri, Authentication authentication, string? username, string credential, int timeoutSeconds = 10)
{
    internal Uri BaseUri { get; } = baseUri;
    internal Authentication Authentication { get; } = authentication;
    internal string? Username { get; } = username;
    internal string Credential { get; } = credential;
    internal TimeSpan Timeout { get; } = TimeSpan.FromSeconds(timeoutSeconds);
}
