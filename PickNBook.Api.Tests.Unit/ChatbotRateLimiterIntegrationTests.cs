using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Controllers.Public;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services.Implementations;
using PickNBook.Api.Services.Interfaces;

namespace PickNBook.Api.Tests.Unit;

public class ChatbotRateLimiterIntegrationTests
{
    private static async Task<WebApplication> CreateTestServerAsync(int perMinuteLimit = 3)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.Configure<ChatbotSettings>(opts =>
        {
            opts.Enabled = true;
            opts.ApiKey = "AQ.integration-test-key";
            opts.MaxMessageLength = 500;
            opts.RateLimitPerMinute = perMinuteLimit;
        });

        builder.Services.AddSingleton<IChatbotKnowledgeProvider, ChatbotKnowledgeProvider>();
        builder.Services.AddHttpClient<IChatbotService, ChatbotService>()
            .ConfigurePrimaryHttpMessageHandler(() => new StubGeminiHandler());

        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, HeaderRoleAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (ctx, token) =>
            {
                ctx.HttpContext.Response.ContentType = "application/json";
                await ctx.HttpContext.Response.WriteAsync(
                    "{\"success\":false,\"code\":\"CHATBOT_RATE_LIMIT\",\"message\":\"Rate limit hit\"}",
                    token);
            };
            options.AddPolicy("ChatbotPolicy", httpContext =>
            {
                var guestId = httpContext.Request.Headers["X-Guest-Id"].ToString();
                var key = string.IsNullOrWhiteSpace(guestId) ? "ip:test" : $"guest:{guestId}";
                return RateLimitPartition.GetFixedWindowLimiter(
                    key,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = perMinuteLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    });
            });
        });

        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ChatbotController).Assembly);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task PublicChatEndpoint_EnforcesRateLimitAndRoleIsolationOverHttp()
    {
        await using var app = await CreateTestServerAsync(perMinuteLimit: 3);
        var client = app.GetTestClient();

        // 1. Config endpoint never leaks ApiKey
        var cfgRes = await client.GetAsync("/api/public/chat/config");
        Assert.Equal(HttpStatusCode.OK, cfgRes.StatusCode);
        var cfgBody = await cfgRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("apiKey", cfgBody, StringComparison.OrdinalIgnoreCase);

        // 2. Admin / Agent roles are rejected with 403
        using var adminReq = new HttpRequestMessage(HttpMethod.Post, "/api/public/chat")
        {
            Content = new StringContent("{\"message\":\"hello\"}", Encoding.UTF8, "application/json")
        };
        adminReq.Headers.Add("X-Test-Role", AuthRoles.Admin);
        var adminRes = await client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.Forbidden, adminRes.StatusCode);

        // 3. Guest requests succeed up to limit, then 4th returns 429
        for (int i = 1; i <= 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/public/chat")
            {
                Content = new StringContent("{\"message\":\"Bus cancellation policy?\"}", Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Guest-Id", "guest_test-001");
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var dto = await res.Content.ReadFromJsonAsync<ChatbotResponse>();
            Assert.NotNull(dto);
            Assert.True(dto!.Success);
        }

        using var rateLimitedReq = new HttpRequestMessage(HttpMethod.Post, "/api/public/chat")
        {
            Content = new StringContent("{\"message\":\"One more\"}", Encoding.UTF8, "application/json")
        };
        rateLimitedReq.Headers.Add("X-Guest-Id", "guest_test-001");
        var blockedRes = await client.SendAsync(rateLimitedReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedRes.StatusCode);
        var blockedBody = await blockedRes.Content.ReadAsStringAsync();
        Assert.Contains("CHATBOT_RATE_LIMIT", blockedBody);
    }

    private sealed class HeaderRoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public HeaderRoleAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var roleValues) ||
                string.IsNullOrWhiteSpace(roleValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, "99"),
                new(ClaimTypes.Role, roleValues.ToString())
            };
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class StubGeminiHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            const string geminiJson = """
            {
              "candidates": [{
                "content": {
                  "parts": [{ "text": "{\"reply\":\"Bus refunds take 5-10 business days.\",\"intent\":\"refund_help\",\"vertical\":\"bus\"}" }]
                }
              }]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(geminiJson, Encoding.UTF8, "application/json")
            });
        }
    }
}
