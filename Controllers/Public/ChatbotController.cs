using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services.Interfaces;

namespace PickNBook.Api.Controllers.Public;

/// <summary>
/// User-side, zero-DB travel chatbot API proxy.
/// </summary>
[ApiController]
[Route("api/public/chat")]
[AllowAnonymous]
public class ChatbotController : ControllerBase
{
    private readonly IChatbotService _chatbotService;

    public ChatbotController(IChatbotService chatbotService)
    {
        _chatbotService = chatbotService;
    }

    [HttpGet("config")]
    public IActionResult GetConfig()
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Assistant is available on the customer portal only."
            });
        }

        return Ok(_chatbotService.GetPublicConfig());
    }

    [HttpPost]
    [EnableRateLimiting("ChatbotPolicy")]
    public async Task<IActionResult> SendMessage(
        [FromBody] ChatbotRequest? request,
        CancellationToken cancellationToken)
    {
        if (IsPrivilegedPortalRole())
        {
            return StatusCode(403, new
            {
                success = false,
                code = "USER_PORTAL_ONLY",
                message = "PickNBook Assistant is available on the customer portal only."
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

        var result = await _chatbotService.SendMessageAsync(request, cancellationToken);
        if (!result.Success)
        {
            return StatusCode(result.HttpStatusCode is >= 400 and <= 599 ? result.HttpStatusCode : 502, result);
        }

        return Ok(result);
    }

    private bool IsPrivilegedPortalRole()
    {
        if (User?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var role = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("role")?.Value;
        return AuthRoles.IsAdminScope(role) ||
               string.Equals(role, AuthRoles.Agent, System.StringComparison.OrdinalIgnoreCase);
    }
}
