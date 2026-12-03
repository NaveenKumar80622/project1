using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PickNBook.Api.Controllers.Public;
using PickNBook.Api.Extensions;
using PickNBook.Api.Infrastructure.Logging;
using PickNBook.Api.Middleware;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Xunit;

namespace PickNBook.Api.Tests.Unit;

public class TravelAssistantPhase1P0RegressionTests
{
    [Fact]
    public void GuestIdentityService_IssuesAndValidatesTokens_RejectsForgedAndTampered()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = "test-only-signing-secret-key-at-least-32-chars!"
            })
            .Build();

        var svc = new TravelAssistantGuestIdentityService(
            Options.Create(new TravelAssistantSettings()),
            config);

        var (guestId, signedToken) = svc.IssueGuestIdentity();
        Assert.StartsWith("tag_", guestId, StringComparison.Ordinal);
        Assert.Equal(guestId, svc.ValidateGuestToken(signedToken));

        // Forged / tampered / legacy raw X-Guest-Id rejected
        Assert.Null(svc.ValidateGuestToken("guest_ta_12345678"));
        Assert.Null(svc.ValidateGuestToken(signedToken + "tamper"));
        Assert.Null(svc.ValidateGuestToken("g1.tag_00000000000000000000000000000000.9999999999.invalidsig"));
    }

    [Fact]
    public void DataMaskingAndJsonPayloadFormatter_MaskAllSrdvSecretsAndKeys()
    {
        const string raw = """
        {
          "ClientId": "180232",
          "UserName": "PickNBk6",
          "Password": "SuperSecretPassword",
          "ApiToken": "6TpEAoGb09eMg4u7pD8qGIDe2hIhAoV6",
          "TraceId": "12345"
        }
        """;

        var masked = JsonPayloadFormatter.Format(raw, PayloadLoggingMode.Beautified, 5000);

        Assert.DoesNotContain("180232", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("PickNBk6", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("SuperSecretPassword", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("6TpEAoGb09eMg4u7pD8qGIDe2hIhAoV6", masked, StringComparison.Ordinal);
        Assert.Contains("***MASKED***", masked, StringComparison.Ordinal);
        Assert.Contains("\"TraceId\"", masked, StringComparison.Ordinal);
    }

    [Fact]
    public void JwtService_IssuesExpiringTokens_AndRejectsWeakSecret()
    {
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = "unit-test-jwt-signing-secret-32-chars-minimum",
                ["Jwt:Issuer"] = "PickNBookApi",
                ["Jwt:Audience"] = "PickNBookUsers",
                ["Jwt:ExpiryMinutes"] = "120",
                ["Jwt:AdminExpiryMinutes"] = "60"
            })
            .Build();

        var jwt = new JwtService(validConfig);
        var tokenStr = jwt.GenerateToken(new User { Id = 12, Email = "user@example.com", Role = "User" });
        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(tokenStr);

        Assert.True(parsed.ValidTo > DateTime.UtcNow.AddMinutes(100));
        Assert.True(parsed.ValidTo <= DateTime.UtcNow.AddMinutes(125));

        var adminTokenStr = jwt.GenerateToken(new User { Id = 1, Email = "admin@example.com", Role = "Admin" });
        var parsedAdmin = new JwtSecurityTokenHandler().ReadJwtToken(adminTokenStr);
        Assert.True(parsedAdmin.ValidTo <= DateTime.UtcNow.AddMinutes(65));

        var weakConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Secret"] = "short" })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new JwtService(weakConfig).GenerateToken(new User { Id = 1, Email = "a@b.com", Role = "User" }));
    }

    [Fact]
    public async Task UntrustedForwardedHeaders_AreIgnoredByIpHelpersAndMiddleware()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4";
        ctx.Request.Headers["CF-Connecting-IP"] = "5.6.7.8";

        Assert.Equal("10.0.0.5", ctx.GetClientIpAddress());

        var mw = new RealClientIpResolverMiddleware(_ => Task.CompletedTask);
        await mw.InvokeAsync(ctx);
        Assert.Equal("10.0.0.5", ctx.Items["RealIpAddress"]);
    }

    [Fact]
    public async Task HttpGuestIsolation_And_RateLimitPartitioning_RejectRawXGuestIdBypass()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var scopeProvider = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        var gemini = new FakeGeminiTravelAssistantClient((_, _, _) => Task.FromResult(new GeminiTurnResult
        {
            Success = true,
            Text = "Isolated response"
        }));
        var assistantService = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, settings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService());

        var guestSvc = new TravelAssistantGuestIdentityService(
            Options.Create(settings),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = "test-guest-hmac-secret-at-least-32-chars"
            }).Build());

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ITravelAssistantService>(assistantService);
        builder.Services.AddSingleton<ITravelAssistantGuestIdentityService>(guestSvc);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddPolicy("TravelAssistantPolicy", httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "test";
                return RateLimitPartition.GetFixedWindowLimiter($"ta:ip:{ip}", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 2,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
            });
            options.AddPolicy("TravelAssistantConfigPolicy", _ =>
                RateLimitPartition.GetNoLimiter("cfg"));
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(TravelAssistantController).Assembly);

        var app = builder.Build();
        app.UseRateLimiter();
        app.MapControllers();
        await app.StartAsync();

        try
        {
            var client = app.GetTestClient();

            // 1. Client A sends chat without token -> server issues signed guest token header
            using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/public/travel-assistant/chat")
            {
                Content = JsonContent.Create(new TravelAssistantRequestDto { Message = "Hello" })
            };
            req1.Headers.Add("X-Guest-Id", "spoofed_guest_12345");
            var res1 = await client.SendAsync(req1);
            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
            Assert.True(res1.Headers.TryGetValues(TravelAssistantController.GuestTokenHeaderName, out var tokenVals));
            var issuedToken = System.Linq.Enumerable.First(tokenVals);
            var body1 = await res1.Content.ReadFromJsonAsync<TravelAssistantResponseDto>();
            Assert.NotNull(body1);

            // 2. Client B rotates X-Guest-Id to the same spoofed value WITHOUT server-signed token -> gets 403 ACCESS DENIED
            using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/public/travel-assistant/chat")
            {
                Content = JsonContent.Create(new TravelAssistantRequestDto
                {
                    Message = "Hijack",
                    ConversationId = body1!.ConversationId
                })
            };
            req2.Headers.Add("X-Guest-Id", "spoofed_guest_12345");
            var res2 = await client.SendAsync(req2);
            Assert.Equal(HttpStatusCode.Forbidden, res2.StatusCode);

            // 3. Rotating X-Guest-Id cannot bypass the 2-request IP rate limit (3rd request returns 429)
            using var req3 = new HttpRequestMessage(HttpMethod.Post, "/api/public/travel-assistant/chat")
            {
                Content = JsonContent.Create(new TravelAssistantRequestDto { Message = "Bypass?" })
            };
            req3.Headers.Add("X-Guest-Id", "another_spoofed_id_99999");
            var res3 = await client.SendAsync(req3);
            Assert.Equal(HttpStatusCode.TooManyRequests, res3.StatusCode);

            Assert.NotEmpty(issuedToken);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Orchestrator_EnforcesMaxGeminiRequestsPerTurnBudget()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var scopeProvider = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        settings.MaxFunctionCallsPerTurn = 5;
        settings.MaxGeminiRequestsPerTurn = 2;

        int faqIdx = 0;
        var gemini = new FakeGeminiTravelAssistantClient((req, turnIdx, _) =>
        {
            faqIdx++;
            using var doc = System.Text.Json.JsonDocument.Parse($$"""{"query":"faq {{faqIdx}}"}""");
            return Task.FromResult(new GeminiTurnResult
            {
                Success = true,
                RequestsExecuted = 1,
                ModelContent = new Content { Role = "model", Parts = new List<Part> { new() { Text = $"step {turnIdx}" } } },
                FunctionCalls = new List<GeminiFunctionCallRequest>
                {
                    new() { Id = $"g{turnIdx}", Name = "search_travel_faq", Arguments = doc.RootElement.Clone() }
                }
            });
        });

        var service = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, settings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService());

        var res = await service.SendMessageAsync(
            new TravelAssistantRequestDto { Message = "Help with policy" },
            "guest:tag_1234567890abcdef1234567890abcdef", null, "tag_1234567890abcdef1234567890abcdef");

        Assert.True(res.Success);
        Assert.Equal(2, gemini.CallCount);
    }
}
