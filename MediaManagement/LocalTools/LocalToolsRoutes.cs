using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.LocalTools;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAdminDesk;

public sealed partial class DiagnosticsController
{
    // Administrator-only summary of local helper jobs (counts only; no file paths or titles).
    [HttpGet("MediaManagement/LocalTools")]
    public IActionResult ReadLocalTools()
    {
        if (!IsAccountAdministrator()) return Forbid();
        return HttpContext.RequestServices?.GetService<LocalToolsService>() is { } tools
            ? new JsonResult(tools.Read(), MediaWireFormat) : StatusCode(503);
    }
}
