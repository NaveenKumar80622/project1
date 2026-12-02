using System;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services.Implementations;

namespace PickNBook.Api.Tests.Unit;

public class ChatbotKnowledgeProviderTests
{
    private readonly ChatbotKnowledgeProvider _provider = new();

    [Fact]
    public void BuildSearchAction_Flight_FormatsAirportIataAndQueryParams()
    {
        var today = new DateOnly(2026, 12, 2);
        var action = _provider.BuildSearchAction(
            "flight",
            "Hyderabad",
            "Goa",
            "2026-12-05",
            null,
            2,
            0,
            null,
            "oneway",
            today);

        Assert.NotNull(action);
        Assert.Equal("prefill_search", action!.Type);
        Assert.StartsWith("/search/flights?", action.Path);
        Assert.Contains("source=Hyderabad%20%28HYD%29", action.Path);
        Assert.Contains("destination=Goa%20%28GOI%29", action.Path);
        Assert.Contains("departureDate=2026-12-05", action.Path);
        Assert.Contains("travellers=2%20Adults", action.Path);
    }

    [Fact]
    public void BuildSearchAction_PastDateDefaultsToFutureDate()
    {
        var today = new DateOnly(2026, 12, 2);
        var action = _provider.BuildSearchAction(
            "bus",
            "Hyderabad",
            "Bangalore",
            "2025-01-01",
            null,
            null,
            null,
            null,
            "oneway",
            today);

        Assert.NotNull(action);
        Assert.StartsWith("/search/buses?", action!.Path);
        Assert.Contains("departureDate=2026-12-03", action.Path);
    }

    [Fact]
    public void BuildSearchAction_Hotel_EnsuresCheckoutAfterCheckin()
    {
        var today = new DateOnly(2026, 12, 2);
        var action = _provider.BuildSearchAction(
            "hotel",
            null,
            "Goa",
            "2026-12-10",
            "2026-12-10",
            2,
            1,
            1,
            null,
            today);

        Assert.NotNull(action);
        Assert.StartsWith("/search/hotels?", action!.Path);
        Assert.Contains("destination=Goa", action.Path);
        Assert.Contains("checkInDate=2026-12-10", action.Path);
        Assert.Contains("checkOutDate=2026-12-11", action.Path);
        Assert.Contains("adults=2", action.Path);
        Assert.Contains("children=1", action.Path);
    }

    [Theory]
    [InlineData("/search/flights?source=HYD", true)]
    [InlineData("/print-ticket", true)]
    [InlineData("/legal/refund-cancellation-policy", true)]
    [InlineData("/contact-us", true)]
    [InlineData("https://evil.example/steal", false)]
    [InlineData("//evil.example", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/admin/payments", false)]
    [InlineData("/api/public/chat", false)]
    [InlineData("/b2b/dashboard", false)]
    public void SanitizeInternalPath_EnforcesCustomerRouteWhitelist(string rawPath, bool expectedAllowed)
    {
        var sanitized = _provider.SanitizeInternalPath(rawPath);
        if (expectedAllowed)
        {
            Assert.NotNull(sanitized);
        }
        else
        {
            Assert.Null(sanitized);
        }
    }

    [Fact]
    public void BuildFallbackResponse_RefundQuestion_ReturnsPolicyLink()
    {
        var response = _provider.BuildFallbackResponse(
            "How long does bus refund take?",
            new DateOnly(2026, 12, 2),
            new ChatbotPageContext { CurrentPath = "/" });

        Assert.True(response.IsFallback);
        Assert.Equal("refund_help", response.Intent);
        Assert.Contains(response.Actions, a => a.Path == "/legal/refund-cancellation-policy");
    }
}
