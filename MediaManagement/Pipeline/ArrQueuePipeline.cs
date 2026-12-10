using System.Globalization;
using System.Text.Json;
using static Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Adapters.AdapterJson;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Reads the Sonarr/Radarr v3 queue in bounded pages (GET only) and groups rows by download.
internal sealed class ArrQueuePipeline(IntegrationHttp http)
{
    internal const int PageSize = 250;
    internal const int MaximumPages = 8;
    // Sonarr status messages for multi-episode packs are verbose: a live 250-row page reached 1.8 MiB before
    // episode details were included (2026-12-09). Pages are parsed one at a time.
    private const int PageLimit = 6 * 1024 * 1024;
    internal const int EpisodeTextLimit = 240;
    private const int TextLimit = 300;

    internal sealed record Result(PipelineSource Source, IReadOnlyList<PipelineDownload> Downloads);

    internal async Task<Result> Read(IntegrationId id, IntegrationConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var service = IntegrationRegistry.Resolve(id.ToString()).Key;
        // Sonarr can embed each row's episode (season/episode numbers), avoiding one lookup per download.
        var unknownParameter = id == IntegrationId.Sonarr ? "includeUnknownSeriesItems=true&includeEpisode" : "includeUnknownMovieItems";
        var rows = new List<QueueRow>();
        var fetched = 0; // records returned, including any that could not be parsed
        var total = 0;
        for (var page = 1; page <= MaximumPages; page++)
        {
            JsonDocument document;
            try
            {
                document = await http.ReadJson(connection,
                    $"api/v3/queue?page={page}&pageSize={PageSize}&{unknownParameter}=true", PageLimit, cancellationToken);
            }
            catch (IntegrationReadException e)
            {
                return new(new(service, "unavailable", fetched, total, false, Diagnostic(e.Failure)), []);
            }
            using (document)
            {
                var root = document.RootElement;
                if (Count(root, "totalRecords") is not { } reported || !root.TryGetProperty("records", out var records)
                    || records.ValueKind != JsonValueKind.Array)
                    return new(new(service, "unavailable", fetched, total, false, "invalid-response"), []);
                total = reported;
                foreach (var record in records.EnumerateArray())
                    if (QueueRow.Parse(record) is { } row) rows.Add(row);
                fetched += records.GetArrayLength();
                if (records.GetArrayLength() < PageSize || fetched >= total) break;
            }
        }

        var downloads = rows.GroupBy(row => row.Key, StringComparer.Ordinal)
            .Select(group => Summarize(service, group.ToArray(), now)).ToArray();
        return new(new(service, "read", fetched, total, fetched < total, null), downloads);
    }

    private static PipelineDownload Summarize(string service, QueueRow[] rows, DateTimeOffset now)
    {
        var classified = rows.Select(row => (Row: row, Class: Classify(row, now))).ToArray();
        var worst = classified.OrderByDescending(item => item.Class.Severity).ThenByDescending(item => item.Class.Stage).First();
        var first = rows.OrderBy(row => row.Added ?? DateTimeOffset.MaxValue).First();
        // Rows of one download repeat the torrent's size; use the largest rather than summing.
        return new(service, worst.Row.Key, first.Title, rows.Length, worst.Class.Stage, worst.Class.Severity, first.Added,
            rows.Max(row => row.Size), rows.Max(row => row.SizeLeft), worst.Row.Detail, null,
            rows.Select(row => row.ItemId).OfType<int>().Distinct().Order().Take(PipelineDownload.MaximumItemIds).ToArray(),
            EpisodeRanges(rows));
    }

    // "S01E01–E05, S01E07, S02E01" from the rows' episode numbers; absolute numbers (anime) are appended when
    // every row has one. Null when no row carries episode numbers (Radarr, or Sonarr without includeEpisode).
    internal static string? EpisodeRanges(IReadOnlyCollection<QueueRow> rows)
    {
        var episodes = rows.Where(row => row.Season is not null && row.Episode is not null)
            .Select(row => (Season: row.Season!.Value, Episode: row.Episode!.Value)).Distinct()
            .OrderBy(item => item.Season).ThenBy(item => item.Episode).ToArray();
        if (episodes.Length == 0) return null;
        var parts = new List<string>();
        foreach (var season in episodes.GroupBy(item => item.Season))
            foreach (var (start, end) in Runs(season.Select(item => item.Episode)))
                parts.Add(FormattableString.Invariant($"S{season.Key:00}E{start:00}") + (end > start ? FormattableString.Invariant($"–E{end:00}") : ""));
        var text = Join(parts);
        var absolute = rows.Select(row => row.Absolute).ToArray();
        if (absolute.All(number => number is not null))
            text += " · absolute " + Join(Runs(absolute.Select(number => number!.Value).Distinct())
                .Select(run => run.End > run.Start ? FormattableString.Invariant($"{run.Start}–{run.End}") : FormattableString.Invariant($"{run.Start}")).ToList());
        return text;

        static string Join(List<string> items)
        {
            var text = "";
            for (var index = 0; index < items.Count; index++)
            {
                var next = (index == 0 ? "" : ", ") + items[index];
                if (text.Length + next.Length > EpisodeTextLimit)
                    return text + FormattableString.Invariant($" (+{items.Count - index} more)");
                text += next;
            }
            return text;
        }

        static IEnumerable<(int Start, int End)> Runs(IEnumerable<int> numbers)
        {
            int? start = null, end = null;
            foreach (var number in numbers.Order())
            {
                if (start is null) (start, end) = (number, number);
                else if (number == end + 1) end = number;
                else
                {
                    yield return (start.Value, end!.Value);
                    (start, end) = (number, number);
                }
            }
            if (start is not null) yield return (start.Value, end!.Value);
        }
    }

    // Arr exposes no stable codes for download-client errors, so a few English messages are matched.
    // Unmatched text falls back to the tracked status, so a changed message only loses precision.
    internal static (PipelineStage Stage, PipelineSeverity Severity) Classify(QueueRow row, DateTimeOffset now)
    {
        var state = row.TrackedState;
        var tracked = row.TrackedStatus;
        var error = row.ErrorMessage ?? "";
        if (tracked is null && state is null && row.Status is "delay" or "downloadclientunavailable")
            return (PipelineStage.Pending, PipelineSeverity.Info);
        if (state is "failed" or "failedpending" || row.Status == "failed")
            return (PipelineStage.Failed, PipelineSeverity.Problem);
        if (state == "importblocked") return (PipelineStage.ImportBlocked, PipelineSeverity.Problem);
        if (state == "importpending")
            return tracked is "warning" or "error" ? (PipelineStage.ImportBlocked, PipelineSeverity.Problem)
                : (PipelineStage.ImportWaiting, PipelineSeverity.Info);
        if (state is "importing" or "imported") return (PipelineStage.ImportWaiting, PipelineSeverity.Info);
        if (error.Contains("missing files", StringComparison.OrdinalIgnoreCase))
            return (PipelineStage.MissingFiles, PipelineSeverity.Problem);
        if (error.Contains("stalled", StringComparison.OrdinalIgnoreCase))
            return (PipelineStage.Stalled, PipelineSeverity.Attention);
        if (error.Contains("metadata", StringComparison.OrdinalIgnoreCase))
            return (PipelineStage.FetchingMetadata,
                row.Added is { } added && now - added > TimeSpan.FromHours(6) ? PipelineSeverity.Attention : PipelineSeverity.Info);
        if (tracked is "warning" or "error") return (PipelineStage.Warning, tracked == "error" ? PipelineSeverity.Problem : PipelineSeverity.Attention);
        if (tracked == "ok") return (PipelineStage.Downloading, PipelineSeverity.Info);
        return (PipelineStage.Warning, PipelineSeverity.Attention);
    }

    internal sealed record QueueRow(string Key, string Title, string? Status, string? TrackedStatus, string? TrackedState,
        string? ErrorMessage, string? Detail, DateTimeOffset? Added, long? Size, long? SizeLeft, int? ItemId = null,
        int? Season = null, int? Episode = null, int? Absolute = null)
    {
        internal static QueueRow? Parse(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object) return null;
            var episode = Property(row, "episode");
            var hash = Hash(Text(row, "downloadId"));
            var key = hash ?? (Property(row, "id") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt64(out var rowId)
                ? "row:" + rowId.ToString(CultureInfo.InvariantCulture) : null);
            if (key is null) return null;
            var error = Clean(Text(row, "errorMessage"));
            var message = Property(row, "statusMessages") is { ValueKind: JsonValueKind.Array } messages
                ? messages.EnumerateArray().SelectMany(entry => Property(entry, "messages") is { ValueKind: JsonValueKind.Array } lines
                    ? lines.EnumerateArray().Select(line => line.ValueKind == JsonValueKind.String ? line.GetString() : null)
                    : []).Select(Clean).FirstOrDefault(text => text is not null)
                : null;
            return new(key, Clean(Text(row, "title")) ?? "Untitled download", Text(row, "status")?.ToLowerInvariant(),
                Text(row, "trackedDownloadStatus")?.ToLowerInvariant(), Text(row, "trackedDownloadState")?.ToLowerInvariant(),
                error, error ?? message,
                DateTimeOffset.TryParse(Text(row, "added"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var added) ? added : null,
                Bytes(row, "size"), Bytes(row, "sizeleft"), Id(row, "episodeId") ?? Id(row, "movieId"),
                Number(episode, "seasonNumber", 0), Number(episode, "episodeNumber", 0), Number(episode, "absoluteEpisodeNumber", 1));
        }

        // Season 0 holds specials and some series number pilots E00; absolute numbers start at 1. Negative values are ignored.
        private static int? Number(JsonElement episode, string key, int minimum) =>
            episode.ValueKind == JsonValueKind.Object && Property(episode, key) is { ValueKind: JsonValueKind.Number } value
                && value.TryGetInt32(out var number) && number >= minimum && number <= 100_000 ? number : null;

        private static int? Id(JsonElement row, string key) =>
            Property(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var id) && id > 0 ? id : null;

        private static long? Bytes(JsonElement row, string key) =>
            Property(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
                && number is >= 0 and < 1e15 ? (long)number : null;
    }

    // Torrent info-hashes (v1 SHA-1 or v2 SHA-256). Anything else is not used as a correlation key.
    internal static string? Hash(string? value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : null;

    internal static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length <= TextLimit ? text : text[..TextLimit] + "…";
    }

    internal static string Diagnostic(ReadFailure failure) => failure switch
    {
        ReadFailure.Network => "network-unavailable",
        ReadFailure.Timeout => "request-timeout",
        ReadFailure.Authentication => "authentication-failed",
        ReadFailure.Authorization => "authorization-failed",
        ReadFailure.MissingEndpoint => "endpoint-unsupported",
        ReadFailure.ResponseLimit => "response-limit",
        ReadFailure.RateLimited => "rate-limited",
        ReadFailure.Redirect => "redirect-refused",
        ReadFailure.DestinationDenied => "destination-denied",
        ReadFailure.Unavailable => "service-unavailable",
        _ => "invalid-response"
    };
}
