using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Pipeline;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAdminDesk;

public sealed partial class DiagnosticsController
{
    private PipelineService? Pipeline => HttpContext.RequestServices?.GetService<PipelineService>();

    // Administrator-only: the result names releases and carries Arr status text.
    [HttpGet("MediaManagement/Pipeline")]
    public async Task<IActionResult> ReadMediaPipeline([FromQuery] bool refresh, CancellationToken cancellationToken)
    {
        if (!IsAccountAdministrator()) return Forbid();
        if (Pipeline is not { } pipeline) return StatusCode(503);
        try
        {
            var (outcome, view) = await pipeline.Read(refresh, cancellationToken);
            return outcome switch
            {
                PipelineReadOutcome.Completed => new JsonResult(view, MediaWireFormat),
                PipelineReadOutcome.Busy => StatusCode(429),
                _ => Conflict()
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or InvalidMediaSettingsException or OperationCanceledException)
        {
            return StatusCode(503);
        }
    }
}
