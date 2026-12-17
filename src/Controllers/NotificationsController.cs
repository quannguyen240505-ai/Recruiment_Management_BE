using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Services.Notifications;
using System.Security.Claims;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/notifications")]
[Authorize]
public sealed class NotificationsController(NotificationQueryService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int page = 1, [FromQuery] int pageSize = 10,
        CancellationToken ct = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(userId) || !await service.IsActiveRecipientAsync(userId, ct))
            return Unauthorized();
        if (page < 1 || pageSize < 1 || pageSize > 100)
            return Problem(statusCode: 400, title: "Invalid pagination",
                detail: "page must be >= 1; pageSize must be between 1 and 100.");
        return Ok(await service.ListAsync(userId, page, pageSize, ct));
    }

    [HttpGet("{notificationId}")]
    public async Task<IActionResult> Detail(string notificationId, CancellationToken ct = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(userId) || !await service.IsActiveRecipientAsync(userId, ct))
            return Unauthorized();
        var result = await service.DetailAsync(userId, notificationId, ct);
        return result is null
            ? Problem(statusCode: 404, title: "Notification not found")
            : Ok(result);
    }
}
