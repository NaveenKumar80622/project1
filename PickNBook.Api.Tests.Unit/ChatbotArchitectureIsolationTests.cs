using System;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PickNBook.Api.Controllers.Public;
using PickNBook.Api.Data;
using PickNBook.Api.Services.Implementations;

namespace PickNBook.Api.Tests.Unit;

public class ChatbotArchitectureIsolationTests
{
    [Fact]
    public void ChatbotComponents_MustHaveZeroDatabaseOrBookingDependencies()
    {
        var forbiddenTypes = new[]
        {
            typeof(AppDbContext),
            typeof(DbContext),
            typeof(IConfiguration)
        };

        var forbiddenNameSubstrings = new[]
        {
            "DbContext",
            "SqlConnection",
            "MySqlConnection",
            "BookingOrchestrator",
            "BookingHistory",
            "Srdv",
            "Cashfree",
            "PaymentService",
            "Wallet",
            "TicketEmail"
        };

        var chatbotTypes = new[]
        {
            typeof(ChatbotController),
            typeof(ChatbotService),
            typeof(ChatbotKnowledgeProvider)
        };

        foreach (var type in chatbotTypes)
        {
            var ctorParams = type.GetConstructors().SelectMany(c => c.GetParameters()).ToList();
            var fields = type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).ToList();

            foreach (var p in ctorParams)
            {
                Assert.DoesNotContain(forbiddenTypes, f => f.IsAssignableFrom(p.ParameterType));
                foreach (var forbidden in forbiddenNameSubstrings)
                {
                    Assert.DoesNotContain(forbidden, p.ParameterType.Name, StringComparison.OrdinalIgnoreCase);
                }
            }

            foreach (var f in fields)
            {
                Assert.DoesNotContain(forbiddenTypes, ft => ft.IsAssignableFrom(f.FieldType));
                foreach (var forbidden in forbiddenNameSubstrings)
                {
                    Assert.DoesNotContain(forbidden, f.FieldType.Name, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public void ChatbotController_MustAllowAnonymousAndApplyChatbotRateLimitPolicy()
    {
        var controllerType = typeof(ChatbotController);
        Assert.NotNull(controllerType.GetCustomAttribute<AllowAnonymousAttribute>());

        var sendMethod = controllerType.GetMethod(nameof(ChatbotController.SendMessage));
        Assert.NotNull(sendMethod);
        var rateLimitAttr = sendMethod!.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(rateLimitAttr);
        Assert.Equal("ChatbotPolicy", rateLimitAttr!.PolicyName);
    }
}
