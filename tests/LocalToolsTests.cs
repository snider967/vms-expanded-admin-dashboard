using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.LocalTools;

internal static class LocalToolsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);

    internal static void Run()
    {
        if (OperatingSystem.IsWindows()) return; // Uses Unix file modes; the plugin's coverage source is Linux-only.
        var temp = Directory.CreateTempSubdirectory("vms-tools-");
        try
        {
            var path = Path.Combine(temp.FullName, "coverage.json");

            // Real audit schema, large enough to force many buffer refills, with one string bigger than the buffer.
            File.WriteAllText(path, Coverage(Now.AddHours(-2), records: 20_000, hugeString: true));
            Check(new FileInfo(path).Length > 4 * 1024 * 1024, "Fixture must be multi-megabyte.");
            var view = SubtitleCoverage.Read(path, Now);
            Check(view is { Status: "read", Stale: false, DiscoveredFiles: 8348, InspectedFiles: 8348, ExternalCandidates: 4109,
                    EmbeddedCandidates: 812, JellyfinIndexedFiles: 8001, DiagnosticCode: null }
                && view.GeneratedAt == Now.AddHours(-2)
                && view.StatusCounts.Count == 3 && view.StatusCounts["external_candidate"] == 4109 && view.StatusCounts["no_candidate"] == 3427,
                "Coverage summary was not read correctly.");
            var serialized = JsonSerializer.Serialize(view);
            Check(!serialized.Contains("/mnt/") && !serialized.Contains("Movies") && !serialized.Contains("library_counts"),
                "Per-file records and library details must not be returned.");

            // Bounds and sanitizing of status keys.
            var keys = string.Join(",", Enumerable.Range(0, 40).Select(index => $"\"k{index}\":{index}"));
            File.WriteAllText(path, $$"""{"generated_at":"{{Now.AddHours(-20):O}}","discovered_files":5,"status_counts":{"bad key!":1,"neg":-3,"nested":{"x":1},{{keys}}},"records":[]}""");
            view = SubtitleCoverage.Read(path, Now);
            Check(view is { Status: "read", Stale: true } && view.StatusCounts.Count == 32 && !view.StatusCounts.ContainsKey("bad key!")
                && !view.StatusCounts.ContainsKey("neg") && !view.StatusCounts.ContainsKey("nested") && !view.StatusCounts.ContainsKey("x"),
                "Status counts must be bounded, sanitized and stale after 13 h.");

            // Failure modes.
            File.WriteAllText(path, Coverage(Now, records: 50, hugeString: false)[..^40]);
            Check(SubtitleCoverage.Read(path, Now) is { Status: "unavailable", DiagnosticCode: "invalid-response" }, "A truncated file must be rejected.");
            File.WriteAllText(path, """{"discovered_files":5,"records":[]}""");
            Check(SubtitleCoverage.Read(path, Now).DiagnosticCode == "invalid-response", "A summary without generated_at is not usable.");
            File.WriteAllText(path, "not json");
            Check(SubtitleCoverage.Read(path, Now).DiagnosticCode == "invalid-response", "Invalid JSON must be rejected.");
            Check(SubtitleCoverage.Read(Path.Combine(temp.FullName, "missing.json"), Now).DiagnosticCode == "not-found", "Missing file.");
            Check(SubtitleCoverage.Read(temp.FullName, Now).DiagnosticCode == "not-a-file", "A directory is not a coverage file.");
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.WriteAllText(path, Coverage(Now, 1, false));
                File.SetUnixFileMode(path, UnixFileMode.None);
                Check(SubtitleCoverage.Read(path, Now).DiagnosticCode == "permission-denied", "Unreadable file.");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // Service: cache by file identity, staleness recomputed from the clock.
            var clock = new Clock();
            File.WriteAllText(path, Coverage(Now.AddHours(-1), 10, false));
            var service = new LocalToolsService(clock, () => path);
            var first = service.Read().SubtitleCoverage;
            File.SetUnixFileMode(path, UnixFileMode.None); // a cached read must not touch the file again
            clock.Now = Now.AddHours(13);
            var cached = service.Read().SubtitleCoverage;
            Check(first.Stale == false && cached is { Status: "read", Stale: true } && cached.DiscoveredFiles == first.DiscoveredFiles,
                "An unchanged file must be served from cache with fresh staleness.");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(path, Coverage(Now.AddHours(12), 10, false).Replace("8348", "9000"));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
            Check(service.Read().SubtitleCoverage is { DiscoveredFiles: 9000, Stale: false }, "A changed file must be re-read.");

            // Digest line.
            Check(LocalToolsService.DigestLine(cached) == "Subtitles: 4,109 of 8,348 video files have an external SRT candidate · 812 have an embedded candidate (audit Dec 9 15:00 UTC, stale).",
                "Digest line: " + LocalToolsService.DigestLine(cached));
            Check(LocalToolsService.DigestLine(SubtitleCoverage.Read(Path.Combine(temp.FullName, "missing.json"), Now)) is null,
                "No digest line without a readable audit.");
            Console.WriteLine("Subtitle coverage streaming summary (multi-MB, oversized token), bounds, failure modes, cache and digest line passed.");
        }
        finally
        {
            foreach (var file in temp.GetFiles()) File.SetUnixFileMode(file.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            temp.Delete(recursive: true);
        }
    }

    private static string Coverage(DateTimeOffset generated, int records, bool hugeString)
    {
        var builder = new StringBuilder();
        builder.Append($$$"""{"generated_at":"{{{generated.ToOffset(TimeSpan.FromHours(-4)):yyyy-MM-ddTHH:mm:sszzz}}}","scope":"On-disk unique video files","requirements_per_file":1,"discovered_files":8348,"inspected_files":8348,"bazarr_paths_in_snapshot":7000,"status_counts":{"external_candidate":4109,"no_candidate":3427,"embedded_only":812},"library_counts":{"Movies":{"external_candidate":10}},"jellyfin_indexed_files":8001,"external_candidates_indexed_by_jellyfin":3900,"records":[""");
        for (var index = 0; index < records; index++)
        {
            if (index > 0) builder.Append(',');
            builder.Append($$"""{"path":"/mnt/media/Movies/Film {{index}}/Film.mkv","external":[{"file":"Film.en.srt","codec":"srt","english":true}],"embedded":[{"index":2,"codec":"subrip","language":"eng"}],"jellyfin_item_type":"Movie","external_candidate":true,"embedded_candidate":false}""");
            if (hugeString && index == 3) builder.Append($$""",{"path":"{{new string('x', 200_000)}}"}""");
        }
        builder.Append($$"""],"external_candidates":4109,"embedded_candidates":812,"bazarr_indexed_files":7000}""");
        return builder.ToString();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = LocalToolsTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
