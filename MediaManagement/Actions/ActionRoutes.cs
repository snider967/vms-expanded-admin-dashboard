using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;
using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement.Actions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.RemoteAdminDesk;

public sealed partial class DiagnosticsController
{
    private GuardedActions? Actions => HttpContext.RequestServices?.GetService<GuardedActions>();
    private string CurrentUser => User.FindFirstValue("Jellyfin-UserId") ?? "";

    [HttpGet("MediaManagement/Actions/Settings")]
    public IActionResult ReadActionSettings() =>
        !IsAccountAdministrator() ? Forbid() : Guard(actions => new JsonResult(actions.ReadSettings(), MediaWireFormat));

    [HttpPut("MediaManagement/Actions/Settings")]
    [RequestSizeLimit(1024)]
    [Consumes("application/json")]
    public IActionResult SetActionSettings([FromBody] ActionSettingsChange change) =>
        !IsAccountAdministrator() ? Forbid() : Guard(actions => new JsonResult(actions.SetEnabled(change.Enabled ?? []), MediaWireFormat));

    [HttpPost("MediaManagement/Actions/Preview")]
    [RequestSizeLimit(1024)]
    [Consumes("application/json")]
    public async Task<IActionResult> PreviewAction([FromBody] ActionRequest request, CancellationToken cancellationToken)
    {
        if (!IsAccountAdministrator()) return Forbid();
        if (Actions is not { } actions) return StatusCode(503);
        try
        {
            var (outcome, preview) = await actions.Preview(request.Action ?? "", request.Key ?? "", CurrentUser, cancellationToken);
            return outcome switch
            {
                ActionOutcome.Completed => new JsonResult(preview, MediaWireFormat),
                ActionOutcome.NotFound => NotFound(),
                ActionOutcome.NotApplicable => UnprocessableEntity(),
                ActionOutcome.Busy => StatusCode(429),
                ActionOutcome.Failed => StatusCode(502),
                _ => Conflict()
            };
        }
        catch (Exception e) when (Unavailable(e)) { return StatusCode(503); }
    }

    [HttpPost("MediaManagement/Actions/Execute")]
    [RequestSizeLimit(1024)]
    [Consumes("application/json")]
    public async Task<IActionResult> ExecuteAction([FromBody] ActionConfirmation confirmation, CancellationToken cancellationToken)
    {
        if (!IsAccountAdministrator()) return Forbid();
        if (Actions is not { } actions) return StatusCode(503);
        try
        {
            var (outcome, diagnostic) = await actions.Execute(confirmation.Token ?? "", CurrentUser, cancellationToken);
            return outcome switch
            {
                ActionOutcome.Completed => new JsonResult(new { outcome = "completed" }, MediaWireFormat),
                ActionOutcome.Failed => StatusCode(502, new { outcome = "failed", diagnosticCode = diagnostic }),
                ActionOutcome.Expired => StatusCode(410),
                ActionOutcome.Busy => StatusCode(429),
                _ => Conflict()
            };
        }
        catch (Exception e) when (Unavailable(e)) { return StatusCode(503); }
    }

    // Seerr requests waiting for approval (administrator-only: titles and requester display names).
    [HttpGet("MediaManagement/Requests")]
    public async Task<IActionResult> ReadPendingRequests(CancellationToken cancellationToken)
    {
        if (!IsAccountAdministrator()) return Forbid();
        if (Actions is not { } actions) return StatusCode(503);
        try { return new JsonResult(await actions.Requests.ReadPending(cancellationToken), MediaWireFormat); }
        catch (Exception e) when (Unavailable(e)) { return StatusCode(503); }
    }

    [HttpGet("MediaManagement/Actions/Audit")]
    public IActionResult ReadActionAudit() =>
        !IsAccountAdministrator() ? Forbid() : Guard(actions => new JsonResult(actions.ReadAudit().Reverse().Take(50), MediaWireFormat));

    public sealed record ActionSettingsChange(string[]? Enabled);
    public sealed record ActionRequest(string? Action, string? Key);
    public sealed record ActionConfirmation(string? Token);

    private IActionResult Guard(Func<GuardedActions, IActionResult> operation)
    {
        if (Actions is not { } actions) return StatusCode(503);
        try { return operation(actions); }
        catch (InvalidMediaSettingsException e) { return BadRequest(new { message = e.Message }); }
        catch (Exception e) when (Unavailable(e)) { return StatusCode(503); }
    }

    private static bool Unavailable(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or InvalidMediaSettingsException or OperationCanceledException;
}
