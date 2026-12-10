namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Where a download sits between "requested" and "in the library", as reported by Sonarr/Radarr.
internal enum PipelineStage
{
    Pending, Downloading, FetchingMetadata, Stalled, MissingFiles, ImportWaiting, ImportBlocked, Failed, Warning
}

internal enum PipelineSeverity { Info, Attention, Problem }

internal sealed record TorrentDetail(string State, double Progress, long DownloadBytesPerSecond, int? Seeds, long? EtaSeconds);

// One download (torrent) may cover many queue rows, e.g. a season pack with one row per episode.
// Title and Detail are release names and Arr status text: shown only to administrators, never in
// shareable snapshots or observations.
internal sealed record PipelineDownload(
    string Service, string Key, string Title, int Items, PipelineStage Stage, PipelineSeverity Severity,
    DateTimeOffset? Added, long? Size, long? SizeLeft, string? Detail, TorrentDetail? Torrent, int[]? ItemIds = null,
    string? Episodes = null)
{
    // Episodes: Sonarr only, compact season/episode ranges such as "S01E01–E05, S02E03" (see EpisodeRanges).
    // Sonarr episode IDs or Radarr movie IDs covered by this download (at most 500), used by guarded actions.
    internal const int MaximumItemIds = 500;
}

internal sealed record PipelineSource(string Service, string Status, int Rows, int TotalRecords, bool Truncated, string? DiagnosticCode);

internal sealed record PipelineView(
    DateTimeOffset GeneratedAt, PipelineSource[] Sources, IReadOnlyDictionary<string, int> StageCounts,
    IReadOnlyDictionary<string, int> SeverityCounts, PipelineDownload[] Downloads);
