using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ThemarIP.Application.Common.Interfaces;

namespace ThemarIP.API.Controllers;

public record DeviceTokenRequestDto(string Token, string Platform = "android", bool Enabled = true);
public record NotificationPreferenceRequestDto(bool Enabled);

[ApiController]
[Route("api/notifications")]
[Authorize]
public class NotificationsController : ControllerBase
{
    private readonly ITransactionNotificationService _notifications;

    public NotificationsController(ITransactionNotificationService notifications)
    {
        _notifications = notifications;
    }

    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int take = 50, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var items = await _notifications.GetForUserAsync(userId, take, ct);
        return Ok(items);
    }

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var ok = await _notifications.MarkAsReadAsync(userId, id, ct);
        return ok ? Ok(new { id, isRead = true }) : NotFound();
    }

    [HttpPost("mark-all-read")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        await _notifications.MarkAllAsReadAsync(userId, ct);
        return Ok(new { ok = true });
    }

    [HttpPost("device-token")]
    public async Task<IActionResult> RegisterDeviceToken([FromBody] DeviceTokenRequestDto dto, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (dto == null || string.IsNullOrWhiteSpace(dto.Token))
            return BadRequest(new { message = "Token is required." });
        await _notifications.UpsertDeviceTokenAsync(userId, dto.Token, dto.Platform, dto.Enabled, ct);
        return Ok(new { ok = true });
    }

    [HttpDelete("device-token")]
    public async Task<IActionResult> UnregisterDeviceToken([FromQuery] string token, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(token)) return BadRequest(new { message = "Token is required." });
        await _notifications.RemoveDeviceTokenAsync(userId, token, ct);
        return Ok(new { ok = true });
    }

    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var enabled = await _notifications.AreNotificationsEnabledAsync(userId, ct);
        return Ok(new { enabled });
    }

    [HttpPost("preferences")]
    public async Task<IActionResult> SetPreferences([FromBody] NotificationPreferenceRequestDto dto, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (dto == null) return BadRequest();
        await _notifications.SetNotificationsEnabledAsync(userId, dto.Enabled, ct);
        return Ok(new { enabled = dto.Enabled });
    }
}
