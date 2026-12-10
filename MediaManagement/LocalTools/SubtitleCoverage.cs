using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.LocalTools;

// Reads the summary of the server's own SRT coverage audit (jellyfin-srt-audit.service writes
// /var/lib/jellyfin-srt-audit/coverage.json as the jellyfin user). Streams the file and skips the
// per-file "records" array, so only top-level counts are read and file paths never leave the file.
// Read-only; the plugin never runs or changes the audit.
internal sealed record SubtitleCoverageView(
    string Status, DateTimeOffset? GeneratedAt, bool Stale, int? DiscoveredFiles, int? InspectedFiles,
    int? ExternalCandidates, int? EmbeddedCandidates, int? JellyfinIndexedFiles,
    IReadOnlyDictionary<string, int> StatusCounts, string? DiagnosticCode);

internal static class SubtitleCoverage
{
    internal const string DefaultPath = "/var/lib/jellyfin-srt-audit/coverage.json";
    internal const string PathVariable = "RAD_SRT_COVERAGE_PATH";
    // The audit timer runs every 6 hours; allow two missed runs before calling the summary stale.
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(13);
    private const long MaximumBytes = 256L * 1024 * 1024;
    private const int MaximumStatusKeys = 32;

    internal static string ConfiguredPath() =>
        Environment.GetEnvironmentVariable(PathVariable) is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : DefaultPath;

    internal static SubtitleCoverageView Disabled() =>
        new("disabled", null, false, null, null, null, null, null, new Dictionary<string, int>(), null);

    internal static SubtitleCoverageView Read(string path, DateTimeOffset now)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return Unavailable("not-a-file");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            if (stream.Length > MaximumBytes) return Unavailable("response-limit");
            return Parse(stream, now);
        }
        catch (FileNotFoundException) { return Unavailable("not-found"); }
        catch (DirectoryNotFoundException) { return Unavailable("not-found"); }
        catch (UnauthorizedAccessException) { return Unavailable("permission-denied"); }
        catch (IOException) { return Unavailable("read-failed"); }
        catch (JsonException) { return Unavailable("invalid-response"); }
    }

    internal static SubtitleCoverageView Parse(Stream stream, DateTimeOffset now)
    {
        DateTimeOffset? generated = null;
        int? discovered = null, inspected = null, external = null, embedded = null, indexed = null;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var buffer = new byte[64 * 1024];
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 64 });
        var filled = 0;
        var finished = false;
        var depth = 0;
        string? property = null;
        var skipping = 0; // depth at which a skipped value started (0 = not skipping)
        var inCounts = false;
        string? countKey = null;

        while (!finished)
        {
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            var final = read == 0;
            filled += read;
            var reader = new Utf8JsonReader(buffer.AsSpan(0, filled), final, state);
            while (reader.Read())
            {
                var token = reader.TokenType;
                if (token is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                if (skipping > 0)
                {
                    if (token is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    {
                        if (depth == skipping) skipping = 0;
                        depth--;
                    }
                    continue;
                }
                switch (token)
                {
                    case JsonTokenType.PropertyName when depth == 1:
                        property = reader.GetString();
                        break;
                    case JsonTokenType.PropertyName when depth == 2 && inCounts:
                        countKey = reader.GetString();
                        break;
                    case JsonTokenType.StartObject when depth == 2 && property == "status_counts":
                        inCounts = true;
                        break;
                    case JsonTokenType.StartObject or JsonTokenType.StartArray when depth >= 2:
                        if (!(inCounts && depth == 2)) skipping = depth; // records, library_counts and anything unknown
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        if (depth == 2) inCounts = false;
                        depth--;
                        if (depth == 0) finished = true;
                        break;
                    case JsonTokenType.Number when depth == 2 && inCounts && countKey is not null:
                        if (counts.Count < MaximumStatusKeys && Key(countKey) is { } key && reader.TryGetInt32(out var count) && count >= 0)
                            counts[key] = count;
                        countKey = null;
                        break;
                    case JsonTokenType.Number when depth == 1:
                        int? value = reader.TryGetInt32(out var number) && number >= 0 ? number : null;
                        switch (property)
                        {
                            case "discovered_files": discovered = value; break;
                            case "inspected_files": inspected = value; break;
                            case "external_candidates": external = value; break;
                            case "embedded_candidates": embedded = value; break;
                            case "jellyfin_indexed_files": indexed = value; break;
                        }
                        break;
                    case JsonTokenType.String when depth == 1 && property == "generated_at":
                        if (DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                            generated = at;
                        break;
                }
                if (finished) break;
            }
            if (finished) break;
            if (final) throw new JsonException("Truncated coverage file.");
            state = reader.CurrentState;
            var consumed = (int)reader.BytesConsumed;
            Buffer.BlockCopy(buffer, consumed, buffer, 0, filled - consumed);
            filled -= consumed;
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2); // one token larger than the buffer
        }

        if (generated is null || discovered is null) return Unavailable("invalid-response");
        return new("read", generated, now - generated.Value > StaleAfter, discovered, inspected, external, embedded, indexed, counts, null);
    }

    private static string? Key(string? value) =>
        value is { Length: > 0 and <= 40 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? value : null;

    private static SubtitleCoverageView Unavailable(string code) =>
        new("unavailable", null, false, null, null, null, null, null, new Dictionary<string, int>(), code);
}
