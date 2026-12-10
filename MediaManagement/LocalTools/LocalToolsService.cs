namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.LocalTools;

// Status of this server's own helper jobs: the SRT coverage audit (re-read only when the file changes) and
// the small per-helper status files (HelperStatus) once the helpers write them.
internal sealed class LocalToolsService(TimeProvider clock, Func<string>? coveragePath = null, Func<string>? helperDirectory = null,
    Func<bool>? enabled = null)
{
    private readonly Func<bool> _enabled = enabled ?? (() => true);
    private static readonly SubtitleCoverageView Off = SubtitleCoverage.Disabled();
    private readonly Func<string> _helperDirectory = helperDirectory ?? HelperStatus.ConfiguredDirectory;
    private readonly object _gate = new();
    private readonly Func<string> _coveragePath = coveragePath ?? SubtitleCoverage.ConfiguredPath;
    private (string Path, DateTime Modified, long Length, SubtitleCoverageView View)? _coverage;

    internal sealed record View(SubtitleCoverageView SubtitleCoverage, HelperStatusView[] Helpers, bool Enabled = true);

    // When the feature is off (Media Management settings), no file is touched.
    internal View Read() => !_enabled() ? new(Off, [], false)
        : new(ReadCoverage(), HelperStatus.Read(_helperDirectory(), clock.GetUtcNow()));

    private SubtitleCoverageView ReadCoverage()
    {
        var path = _coveragePath();
        var now = clock.GetUtcNow();
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            file.Refresh();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return SubtitleCoverage.Read(path, now);
        }
        lock (_gate)
        {
            if (file.Exists && _coverage is { } cached && cached.Path == path && cached.Modified == file.LastWriteTimeUtc
                && cached.Length == file.Length)
                return cached.View with { Stale = cached.View.GeneratedAt is { } at && now - at > SubtitleCoverage.StaleAfter };
        }
        var view = SubtitleCoverage.Read(path, now);
        if (view.Status == "read")
            lock (_gate) _coverage = (path, file.LastWriteTimeUtc, file.Length, view);
        return view;
    }

    internal static string? DigestLine(SubtitleCoverageView coverage) =>
        coverage is { Status: "read", DiscoveredFiles: { } total, GeneratedAt: { } at }
            ? FormattableString.Invariant($"Subtitles: {coverage.ExternalCandidates ?? 0:N0} of {total:N0} video files have an external SRT candidate")
                + (coverage.EmbeddedCandidates is { } embedded ? FormattableString.Invariant($" · {embedded:N0} have an embedded candidate") : "")
                + " (audit " + at.UtcDateTime.ToString("MMM d HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture)
                + (coverage.Stale ? ", stale" : "") + ")."
            : null;
}
