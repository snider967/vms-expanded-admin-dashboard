using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.LocalTools;

// Status files written by this server's helper jobs (Vivian, Q11): one small world-readable JSON file per
// helper in a shared directory, counts and codes only. The plugin never runs the helpers and reads nothing
// else of theirs. Schema 1:
//   {"schema":1,"helper":"config-backup","updated_at":"<ISO-8601>","outcome":"ok|warning|failed|running",
//    "last_success_at":"<ISO-8601>|null","expected_interval_minutes":1440,"code":"short-code|null",
//    "counts":{"archives":7}}
internal sealed record HelperStatusView(string Helper, string Label, string Status, string? DiagnosticCode, string? Outcome,
    DateTimeOffset? UpdatedAt, DateTimeOffset? LastSuccessAt, bool Stale, IReadOnlyDictionary<string, long> Counts);

internal static class HelperStatus
{
    internal const string DirectoryVariable = "RAD_HELPER_STATUS_DIR";
    internal const string DefaultDirectory = "/var/lib/vms-helper-status";
    internal const int FileLimit = 16 * 1024;
    private const int MaximumCounts = 16;

    // Known helpers only: an unexpected file in the directory is never shown.
    internal static readonly (string Id, string Label)[] Known =
    [
        ("config-backup", "Config backup"),
        ("srt-acquisition", "SRT acquisition"),
        ("queue-rotation", "qBittorrent queue rotation"),
        ("container-watchdog", "Container watchdog")
    ];

    private static readonly string[] Outcomes = ["ok", "warning", "failed", "running"];

    internal static string ConfiguredDirectory() =>
        Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } configured ? configured : DefaultDirectory;

    internal static HelperStatusView[] Read(string directory, DateTimeOffset now) =>
        Known.Select(helper => ReadOne(directory, helper.Id, helper.Label, now)).ToArray();

    private static HelperStatusView ReadOne(string directory, string id, string label, DateTimeOffset now)
    {
        HelperStatusView Unavailable(string code) => new(id, label, "unavailable", code, null, null, null, false, new Dictionary<string, long>());
        var path = Path.Combine(directory, id + ".json");
        byte[] data;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Unavailable(Directory.Exists(directory) ? "not-found" : "not-set-up");
            if (info.Length > FileLimit) return Unavailable("response-limit");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            data = new byte[FileLimit + 1];
            var total = 0;
            int read;
            while (total < data.Length && (read = stream.Read(data, total, data.Length - total)) > 0) total += read;
            if (total > FileLimit) return Unavailable("response-limit");
            Array.Resize(ref data, total);
        }
        catch (UnauthorizedAccessException) { return Unavailable("permission-denied"); }
        catch (IOException) { return Unavailable("read-failed"); }

        try
        {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Int(root, "schema") != 1 || Text(root, "helper") != id
                || Time(root, "updated_at") is not { } updated)
                return Unavailable("invalid-response");
            var outcome = Text(root, "outcome") is { } value && Outcomes.Contains(value) ? value : null;
            if (outcome is null) return Unavailable("invalid-response");
            var interval = Int(root, "expected_interval_minutes") is { } minutes and > 0 and <= 60 * 24 * 31
                ? TimeSpan.FromMinutes(minutes) : TimeSpan.FromDays(1);
            // Stale after two missed runs (at least 15 minutes); a future timestamp counts as stale too.
            var stale = now - updated > Max(interval * 2, TimeSpan.FromMinutes(15)) || updated - now > TimeSpan.FromMinutes(5);
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            if (root.TryGetProperty("counts", out var list) && list.ValueKind == JsonValueKind.Object)
                foreach (var count in list.EnumerateObject())
                {
                    if (counts.Count >= MaximumCounts) break;
                    if (SafeKey(count.Name) && count.Value.ValueKind == JsonValueKind.Number && count.Value.TryGetInt64(out var number) && number >= 0)
                        counts[count.Name] = number;
                }
            var code = Text(root, "code") is { } raw && SafeKey(raw) ? raw : null;
            return new HelperStatusView(id, label, "read", code, outcome, updated, Time(root, "last_success_at"), stale, counts);
        }
        catch (JsonException)
        {
            return Unavailable("invalid-response");
        }
    }

    internal static string? DigestLine(IEnumerable<HelperStatusView> helpers)
    {
        var read = helpers.Where(helper => helper.Status == "read").ToArray();
        if (read.Length == 0) return null;
        return "Helpers: " + string.Join(" · ", read.Select(helper => helper.Label + " " + (helper.Outcome switch
        {
            "ok" => "OK",
            "running" => "running",
            "warning" => "warning",
            _ => "failed"
        }) + (helper.Stale ? " (stale)" : "")));
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private static bool SafeKey(string value) => value.Length is > 0 and <= 48
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static int? Int(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string? Text(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement root, string key) =>
        Text(root, key) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            && text.Contains('T', StringComparison.Ordinal) ? time : null;
}
