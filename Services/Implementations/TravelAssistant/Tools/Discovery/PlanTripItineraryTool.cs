using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;

public class PlanTripItineraryTool : ITravelAssistantTool
{
    private readonly ITravelAssistantPlacesService _placesService;

    public PlanTripItineraryTool(ITravelAssistantPlacesService placesService)
    {
        _placesService = placesService;
    }

    public string Name => "plan_trip_itinerary";
    public string Description => "Generate a structured multi-day trip itinerary with real local attractions, estimated budget breakdown, and direct hotel/flight/bus search shortcuts.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["destination"] = new() { Type = Type.String, Description = "Target trip destination city or region." },
            ["days"] = new() { Type = Type.Integer, Description = "Number of trip days (1 to 14, default 3)." },
            ["budgetInr"] = new() { Type = Type.Number, Description = "Estimated total budget in INR (default 20000)." },
            ["travellers"] = new() { Type = Type.Integer, Description = "Number of travellers (default 2)." },
            ["originCity"] = new() { Type = Type.String, Description = "Optional departure city for flight/bus search shortcuts." }
        },
        Required = new List<string> { "destination" }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var destination = TravelAssistantToolHelpers.GetString(arguments, "destination");
        if (string.IsNullOrWhiteSpace(destination))
        {
            return TravelAssistantToolExecutionResult.Fail("DESTINATION_REQUIRED", "Please specify a destination city for your trip itinerary.", "general");
        }

        var days = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "days") ?? 3, 1, 14);
        var budget = Math.Max(2000m, TravelAssistantToolHelpers.GetDecimal(arguments, "budgetInr") ?? 20000m);
        var travellers = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "travellers") ?? 2, 1, 10);
        var originCity = TravelAssistantToolHelpers.GetString(arguments, "originCity");
        if (string.IsNullOrWhiteSpace(originCity)) originCity = session.Origin;

        var nearby = await _placesService.DiscoverNearbyPlacesAsync(destination, null, null, "all", 25, cancellationToken);
        var realPlaces = nearby.Places
            .Select(p => p.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(days * 3)
            .ToList();

        var dayPlan = new List<object>();
        for (int d = 1; d <= days; d++)
        {
            var stops = realPlaces.Skip((d - 1) * 3).Take(3).ToList();
            if (stops.Count == 0)
            {
                stops.Add($"Explore top sights & local cuisine in {destination}");
            }

            dayPlan.Add(new
            {
                day = d,
                title = d == 1
                    ? $"Day {d}: Arrival & Highlights in {destination}"
                    : (d == days ? $"Day {d}: Local Markets & Departure" : $"Day {d}: Exploring {destination}"),
                places = stops,
                estimatedLocalCostInr = Math.Round(budget * 0.12m / days, 0)
            });
        }

        var estStay = Math.Round(budget * 0.45m, 0);
        var estTransport = Math.Round(budget * 0.30m, 0);
        var estActivities = Math.Round(budget - estStay - estTransport, 0);

        var start = TravelAssistantToolHelpers.TodayIst().AddDays(7);
        var end = start.AddDays(days);

        var itineraryData = new
        {
            destination,
            days,
            travellers,
            estimatedBudgetInr = budget,
            costNote = "Costs below are estimated planning figures only — select the search buttons below for live confirmed Pick&Book fares.",
            costBreakdown = new
            {
                accommodationEstimateInr = estStay,
                transportEstimateInr = estTransport,
                localFoodAndActivitiesEstimateInr = estActivities
            },
            dayWisePlan = dayPlan
        };

        var card = new TravelAssistantStructuredCardDto
        {
            CardType = "itinerary",
            Title = $"{days}-Day Trip Plan to {destination}",
            Subtitle = $"Est. Budget ₹{budget:N0} · {travellers} Traveller(s)",
            Data = itineraryData,
            Actions = new List<TravelAssistantActionDto>
            {
                new()
                {
                    Type = "navigate",
                    Label = "Search Hotels",
                    Route = $"/search/hotels?destination={Uri.EscapeDataString(destination)}&checkInDate={start:yyyy-MM-dd}&checkOutDate={end:yyyy-MM-dd}&rooms=1&adults={travellers}",
                    Vertical = "hotel"
                },
                new()
                {
                    Type = "prompt",
                    Label = "Search Flights",
                    PromptText = string.IsNullOrWhiteSpace(originCity)
                        ? $"Search flights to {destination} on {start:yyyy-MM-dd}"
                        : $"Search flights from {originCity} to {destination} on {start:yyyy-MM-dd}"
                },
                new()
                {
                    Type = "prompt",
                    Label = "Search Buses",
                    PromptText = string.IsNullOrWhiteSpace(originCity)
                        ? $"Search buses to {destination} on {start:yyyy-MM-dd}"
                        : $"Search buses from {originCity} to {destination} on {start:yyyy-MM-dd}"
                }
            }
        };

        session.Destination = destination;

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = "general",
            ResultType = "itinerary",
            Data = itineraryData,
            Cards = new List<TravelAssistantStructuredCardDto> { card },
            SummaryForModel = $"Created a {days}-day trip plan for {destination} with an estimated budget of ₹{budget:N0} (stay ₹{estStay:N0}, transport ₹{estTransport:N0}, activities ₹{estActivities:N0}) using {realPlaces.Count} real local attractions.",
            StructuredPayloadForModel = itineraryData,
            QuickReplies = new List<string>
            {
                $"Find hotels in {destination}",
                $"Nearby restaurants in {destination}",
                "Show active travel coupons"
            }
        };
    }
}
