using System;
using System.Net;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Services.Implementations.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Booking;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Navigation;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Extensions;

public static class TravelAssistantServiceCollectionExtensions
{
    public static IServiceCollection AddTravelAssistantV2(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<TravelAssistantSettings>(
            configuration.GetSection(TravelAssistantSettings.SectionName));

        var requestTimeoutSec = Math.Clamp(
            configuration.GetValue<int>("TravelAssistant:RequestTimeoutSeconds", 35),
            5,
            60);

        services.AddHttpClient(GeminiTravelAssistantClient.ResilientHttpClientName, client =>
        {
            // Outer StandardResilienceHandler governs attempt & total timeouts
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        .AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(requestTimeoutSec);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds((requestTimeoutSec * 2) + 5);
            options.Retry.MaxRetryAttempts = 1;
            options.Retry.ShouldHandle = args => ValueTask.FromResult(
                args.Outcome.Result?.StatusCode is HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(Math.Max(60, (requestTimeoutSec * 2) + 10));
        });

        services.AddHttpClient<ITravelAssistantSpeechProvider, TravelAssistantSpeechProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
        });

        services.AddHttpClient(TravelAssistantPlacesService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
        });

        services.AddSingleton<TravelAssistantSafetyService>();
        services.AddSingleton<ITravelAssistantGuestIdentityService, TravelAssistantGuestIdentityService>();
        services.AddSingleton<ITravelAssistantKnowledgeProvider, TravelAssistantKnowledgeProvider>();

        services.AddScoped<ITravelAssistantPlacesService, TravelAssistantPlacesService>();
        services.AddScoped<IGeminiTravelAssistantClient, GeminiTravelAssistantClient>();
        services.AddScoped<ITravelAssistantSessionService, TravelAssistantSessionService>();
        services.AddScoped<ITravelAssistantAnalyticsService, TravelAssistantAnalyticsService>();

        // Strictly read-only Bus tools
        services.AddScoped<ITravelAssistantTool, SearchBusesTool>();
        services.AddScoped<ITravelAssistantTool, GetBusDetailsTool>();
        services.AddScoped<ITravelAssistantTool, GetBusSeatLayoutReadOnlyTool>();

        // Strictly read-only Flight tools
        services.AddScoped<ITravelAssistantTool, SearchFlightsTool>();
        services.AddScoped<ITravelAssistantTool, GetFlightFareQuoteTool>();
        services.AddScoped<ITravelAssistantTool, GetFlightFareRulesTool>();
        services.AddScoped<ITravelAssistantTool, GetFlightSeatMapReadOnlyTool>();

        // Strictly read-only Hotel tools
        services.AddScoped<ITravelAssistantTool, SearchHotelsTool>();
        services.AddScoped<ITravelAssistantTool, GetHotelInfoTool>();
        services.AddScoped<ITravelAssistantTool, GetHotelRoomsTool>();
        services.AddScoped<ITravelAssistantTool, RecheckHotelAvailabilityReadOnlyTool>();

        // Strictly read-only Discovery, Comparison, Coupons, Bookings, Nearby & FAQ/Navigation tools
        services.AddScoped<ITravelAssistantTool, CompareTravelOptionsTool>();
        services.AddScoped<ITravelAssistantTool, FilterStoredResultsTool>();
        services.AddScoped<ITravelAssistantTool, SearchTravelFaqTool>();
        services.AddScoped<ITravelAssistantTool, BuildTravelNavigationTool>();
        services.AddScoped<ITravelAssistantTool, GetOffersAndCouponsTool>();
        services.AddScoped<ITravelAssistantTool, ValidateCouponTool>();
        services.AddScoped<ITravelAssistantTool, GetMyBookingsTool>();
        services.AddScoped<ITravelAssistantTool, CheckRefundStatusTool>();
        services.AddScoped<ITravelAssistantTool, FindNearbyPlacesTool>();
        services.AddScoped<ITravelAssistantTool, PlanTripItineraryTool>();

        services.AddScoped<TravelAssistantFunctionRegistry>();
        services.AddScoped<ITravelAssistantOrchestrator, TravelAssistantOrchestrator>();
        services.AddScoped<ITravelAssistantService, TravelAssistantService>();

        services.AddSingleton<TravelAssistantRetentionHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<TravelAssistantRetentionHostedService>());

        return services;
    }
}
