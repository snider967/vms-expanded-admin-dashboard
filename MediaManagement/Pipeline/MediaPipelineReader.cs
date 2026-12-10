using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;

// Shared by the scheduled diagnostic scan and the daily digest. Uses the polling cache as-is and the
// pipeline's own cache (so a scan reads the Arr queues at most once a minute). Any failure yields
// "not available" rather than failing the scan or digest.
internal static class MediaPipelineReader
{
    internal sealed record Snapshot(MediaPolling.PollingView? Polling, PipelineView? Pipeline);

    internal static async Task<Snapshot> Read(IServiceProvider? services, CancellationToken cancellationToken)
    {
        if (services?.GetService<MediaPolling>() is not { IsEnabled: true } polling) return new(null, null);
        // "Media alerts and digest section" switch (Media Management settings). Off: nothing is read.
        if (services.GetService<MediaBrowser.Common.Configuration.IApplicationPaths>() is { } paths
            && !new MediaManagementSettings(paths.DataPath).MediaAlertsEnabled()) return new(null, null);
        var view = polling.CachedView();
        if (services.GetService<PipelineService>() is not { } pipeline) return new(view, null);
        try
        {
            var (outcome, result) = await pipeline.Read(false, cancellationToken);
            return new(view, outcome == PipelineReadOutcome.Disabled ? null : result);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or SqliteException or InvalidMediaSettingsException
            || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(view, null);
        }
    }
}
