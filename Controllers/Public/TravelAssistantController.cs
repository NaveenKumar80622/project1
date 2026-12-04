using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Controllers.Public;

/// <summary>
/// Isolated V2 AI Conversational Travel Discovery Assistant API.
/// Strictly read-only with respect to travel inventory and transactions.
/// </summary>
[ApiController]
[Route("api/public/travel-assistant")]
[AllowAnonymous]
public class TravelAssistantController : ControllerBase
{
    public const string GuestTokenCookieName = "pnb_ta_guest";
    public const string GuestTokenHeaderName = "X-TravelAssistant-Guest-Token";

    private readonly ITravelAssistantService _assistantService;
    private readonly ITravelAssistantGuestIdentityService _guestIdentity;

    public TravelAssistantController(
        ITravelAssistantService assistantService,
        ITravelAssistantGuestIdentityService? guestIdentity = null)
    {
        _assistantService = assistantService;
        _guestIdentity = guestIdentity ?? new Services.Implementations.TravelAssistant.AI.TravelAssistantGuestIdentityService(
            Microsoft.Extensions.Options.Options.Create(new Models.Config.TravelAssistantSettings()),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    }

    [HttpGet("config")]
    [EnableRateLimiting("TravelAssistantConfigPolicy")]
    public IActionResult GetConfig()
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Travel Assistant is available on the customer portal only."
            });
        }

        return Ok(_assistantService.GetPublicConfig());
    }

    [HttpPost("chat")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Chat(
        [FromBody] TravelAssistantRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Travel Assistant is available on the customer portal only."
            });
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Message))
        {
            return BadRequest(new
            {
                success = false,
                code = "MESSAGE_REQUIRED",
                message = "Message cannot be empty."
            });
        }

        var (ownerKey, userId, guestId) = ResolveOwnerIdentity();
        var result = await _assistantService.SendMessageAsync(request, ownerKey, userId, guestId, cancellationToken);

        if (!result.Success)
        {
            return StatusCode(result.HttpStatusCode is >= 400 and <= 599 ? result.HttpStatusCode : 502, result);
        }

        return Ok(result);
    }

    [HttpPost("voice")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(5242880)]
    public async Task<IActionResult> Voice(
        [FromBody] TravelAssistantVoiceRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Travel Assistant is available on the customer portal only."
            });
        }

        if (request == null)
        {
            return BadRequest(new { success = false, code = "REQUEST_REQUIRED", message = "Voice request payload is required." });
        }

        var (ownerKey, userId, guestId) = ResolveOwnerIdentity();
        var result = await _assistantService.ProcessVoiceAsync(request, ownerKey, userId, guestId, cancellationToken);
        if (!result.Success)
        {
            return StatusCode(result.HttpStatusCode is >= 400 and <= 599 ? result.HttpStatusCode : 502, result);
        }

        return Ok(result);
    }

    [HttpPost("session/reset")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> ResetSession(
        [FromBody] TravelAssistantResetRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Travel Assistant is available on the customer portal only."
            });
        }

        var (ownerKey, _, _) = ResolveOwnerIdentity();
        var cleared = await _assistantService.ResetSessionAsync(request?.ConversationId, ownerKey, cancellationToken);
        return Ok(new { success = true, cleared });
    }

    [HttpPost("analytics/click")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> TrackClick(
        [FromBody] TravelAssistantAnalyticsClickDto? request,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new { success = false, code = "USER_PORTAL_ONLY" });
        }

        if (request == null)
        {
            return BadRequest(new { success = false, code = "REQUEST_REQUIRED" });
        }

        var (ownerKey, _, _) = ResolveOwnerIdentity();
        await _assistantService.RecordAnalyticsClickAsync(request, ownerKey, cancellationToken);
        return Ok(new { success = true });
    }

    [HttpPost("nearby-places")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> NearbyPlaces(
        [FromBody] NearbyPlacesApiRequest? request,
        [FromServices] ITravelAssistantPlacesService placesService,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new { success = false, code = "USER_PORTAL_ONLY" });
        }

        if (request == null || (string.IsNullOrWhiteSpace(request.Destination) && (!request.Latitude.HasValue || !request.Longitude.HasValue)))
        {
            return BadRequest(new { success = false, code = "LOCATION_REQUIRED", message = "Provide destination or latitude/longitude." });
        }

        var res = await placesService.DiscoverNearbyPlacesAsync(
            request.Destination,
            request.Latitude,
            request.Longitude,
            request.Category,
            request.RadiusKm ?? 10,
            cancellationToken);

        return Ok(res);
    }

    [HttpPost("validate-coupon")]
    [EnableRateLimiting("TravelAssistantPolicy")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> ValidateCoupon(
        [FromBody] System.Text.Json.JsonElement payload,
        [FromServices] System.Collections.Generic.IEnumerable<PickNBook.Api.Services.Interfaces.TravelAssistant.ITravelAssistantTool> tools,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new { success = false, code = "USER_PORTAL_ONLY" });
        }

        var tool = System.Linq.Enumerable.FirstOrDefault(tools, t => t.Name == "validate_coupon");
        if (tool == null)
        {
            return NotFound(new { success = false, message = "Coupon validation tool unavailable." });
        }

        var res = await tool.ExecuteAsync(payload, new PickNBook.Api.Models.DTOs.TravelAssistant.TravelAssistantSessionDto(), cancellationToken);
        return Ok(new { success = res.Success, data = res.Data, message = res.SummaryForModel });
    }

    public sealed class NearbyPlacesApiRequest
    {
        public string? Destination { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public string? Category { get; set; }
        public int? RadiusKm { get; set; }
    }

    private (string OwnerKey, int? UserId, string? GuestId) ResolveOwnerIdentity()
    {
        if (User?.Identity?.IsAuthenticated == true)
        {
            var rawUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (!string.IsNullOrWhiteSpace(rawUserId))
            {
                int? parsedId = int.TryParse(rawUserId, out var uid) ? uid : null;
                return ($"user:{rawUserId.Trim()}", parsedId, null);
            }
        }

        // Only accept server-signed guest tokens (cookie or dedicated header).
        // Raw client X-Guest-Id and shared IP fallback are never used for ownership.
        var cookieToken = Request?.Cookies[GuestTokenCookieName];
        var headerToken = Request?.Headers[GuestTokenHeaderName].ToString();

        var verifiedGuestId = _guestIdentity.ValidateGuestToken(cookieToken)
                              ?? _guestIdentity.ValidateGuestToken(headerToken);

        if (!string.IsNullOrWhiteSpace(verifiedGuestId))
        {
            return ($"guest:{verifiedGuestId}", null, verifiedGuestId);
        }

        var (newGuestId, signedToken) = _guestIdentity.IssueGuestIdentity();
        if (Response != null)
        {
            Response.Headers[GuestTokenHeaderName] = signedToken;
            Response.Cookies.Append(GuestTokenCookieName, signedToken, new CookieOptions
            {
                HttpOnly = true,
                Secure = Request?.IsHttps ?? false,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                Path = "/",
                MaxAge = TimeSpan.FromDays(7)
            });
        }

        return ($"guest:{newGuestId}", null, newGuestId);
    }

    private bool IsPrivilegedPortalRole()
    {
        if (User?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        foreach (var claim in User.Claims)
        {
            if (!string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(claim.Value)) continue;

            foreach (var rawRole in claim.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var compact = rawRole.Replace("_", string.Empty, StringComparison.Ordinal)
                                     .Replace("-", string.Empty, StringComparison.Ordinal)
                                     .Trim();

                if (AuthRoles.IsAdminScope(rawRole) ||
                    compact.Equals("ADMIN", StringComparison.OrdinalIgnoreCase) ||
                    compact.Equals("SUPERADMIN", StringComparison.OrdinalIgnoreCase) ||
                    compact.Equals("ADMINISTRATOR", StringComparison.OrdinalIgnoreCase) ||
                    compact.Equals("AGENT", StringComparison.OrdinalIgnoreCase) ||
                    compact.Equals("B2B", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
