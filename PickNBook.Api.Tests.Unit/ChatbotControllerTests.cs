using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PickNBook.Api.Controllers.Public;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services.Interfaces;

namespace PickNBook.Api.Tests.Unit;

public class ChatbotControllerTests
{
    private static ChatbotController CreateControllerWithRole(string? role)
    {
        var controller = new ChatbotController(new FakeChatbotService());
        var identity = string.IsNullOrWhiteSpace(role)
            ? new ClaimsIdentity()
            : new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "42"),
                new Claim(ClaimTypes.Role, role)
            }, "Bearer");

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        return controller;
    }

    [Fact]
    public async Task GuestAndCustomerUser_AreAllowed()
    {
        var guestController = CreateControllerWithRole(null);
        var guestCfg = guestController.GetConfig() as OkObjectResult;
        Assert.NotNull(guestCfg);
        Assert.Equal(200, guestCfg!.StatusCode);

        var userController = CreateControllerWithRole(AuthRoles.User);
        var userResp = await userController.SendMessage(new ChatbotRequest { Message = "Hello" }, CancellationToken.None) as OkObjectResult;
        Assert.NotNull(userResp);
        Assert.Equal(200, userResp!.StatusCode);
    }

    [Theory]
    [InlineData(AuthRoles.Admin)]
    [InlineData(AuthRoles.SuperAdmin)]
    [InlineData(AuthRoles.Agent)]
    public async Task PrivilegedPortalRoles_AreRejectedWith403(string role)
    {
        var controller = CreateControllerWithRole(role);

        var cfgResult = controller.GetConfig() as ObjectResult;
        Assert.NotNull(cfgResult);
        Assert.Equal(403, cfgResult!.StatusCode);

        var chatResult = await controller.SendMessage(new ChatbotRequest { Message = "Hi" }, CancellationToken.None) as ObjectResult;
        Assert.NotNull(chatResult);
        Assert.Equal(403, chatResult!.StatusCode);
    }

    [Fact]
    public async Task EmptyMessage_Returns400()
    {
        var controller = CreateControllerWithRole(null);
        var result = await controller.SendMessage(new ChatbotRequest { Message = "   " }, CancellationToken.None) as BadRequestObjectResult;
        Assert.NotNull(result);
        Assert.Equal(400, result!.StatusCode);
    }

    [Fact]
    public async Task UpstreamFailure_ReturnsServiceErrorStatusInsteadOf200()
    {
        var controller = new ChatbotController(new FailingChatbotService())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.SendMessage(new ChatbotRequest { Message = "Hello" }, CancellationToken.None) as ObjectResult;
        Assert.NotNull(result);
        Assert.Equal(502, result!.StatusCode);
    }

    private sealed class FakeChatbotService : IChatbotService
    {
        public ChatbotPublicConfigResponse GetPublicConfig() => new() { Enabled = true, AiConfigured = true, MaxMessageLength = 500 };

        public Task<ChatbotResponse> SendMessageAsync(ChatbotRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatbotResponse { Success = true, HttpStatusCode = 200, Reply = "OK" });
    }

    private sealed class FailingChatbotService : IChatbotService
    {
        public ChatbotPublicConfigResponse GetPublicConfig() => new() { Enabled = true, AiConfigured = true, MaxMessageLength = 500 };

        public Task<ChatbotResponse> SendMessageAsync(ChatbotRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatbotResponse { Success = false, HttpStatusCode = 502, ErrorCode = "AI_AUTH_ERROR", Reply = "Invalid key" });
    }
}
