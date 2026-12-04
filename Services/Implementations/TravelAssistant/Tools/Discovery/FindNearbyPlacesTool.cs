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

public class FindNearbyPlacesTool : ITravelAssistantTool
{
    private readonly ITravelAssistantPlacesService _placesService;

    public FindNearbyPlacesTool(ITravelAssistantPlacesService placesService)
    {
        _placesService = placesService;
    }

    public string Name => "find_nearby_places";
    public string Description => "Discover real nearby tourist attractions, temples, beaches, restaurants, or shopping spots around a city or coordinates, with Google Maps links.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["destination"] = new() { Type = Type.String, Description = "City or landmark name (e.g. Mysore, Goa, Charminar Hyderabad)." },
            ["category"] = new() { Type = Type.String, Description = "Optional category: all, attractions, restaurants, temples, beaches, shopping, family, adventure." },
            ["radiusKm"] = new() { Type = Type.Integer, Description = "Search radius in km (default 10, max 50)." },
            ["latitude"] = new() { Type = Type.Number, Description = "Optional latitude if known." },
            ["longitude"] = new() { Type = Type.Number, Description = "Optional longitude if known." }
        }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var destination = TravelAssistantToolHelpers.GetString(arguments, "destination");
        if (string.IsNullOrWhiteSpace(destination)) destination = session.Destination;
        var category = TravelAssistantToolHelpers.GetString(arguments, "category");
        if (string.IsNullOrWhiteSpace(category)) category = "all";
        var radiusKm = TravelAssistantToolHelpers.GetInt(arguments, "radiusKm") ?? 10;
        var lat = TravelAssistantToolHelpers.GetDouble(arguments, "latitude");
        var lng = TravelAssistantToolHelpers.GetDouble(arguments, "longitude");

        var discovery = await _placesService.DiscoverNearbyPlacesAsync(destination, lat, lng, category, radiusKm, cancellationToken);
        if (!discovery.Success)
        {
            return TravelAssistantToolExecutionResult.Fail("PLACES_LOOKUP_FAILED", discovery.Message ?? "Could not find nearby places.", "hotel");
        }

        var cards = discovery.Places.Take(8).Select(p => new TravelAssistantStructuredCardDto
        {
            CardType = "nearby_place",
            Title = p.Name,
            Subtitle = $"{p.Category} · {p.DistanceLabel}",
            Data = new
            {
                name = p.Name,
                category = p.Category,
                distanceKm = p.DistanceKm,
                distanceLabel = p.DistanceLabel,
                description = p.Description,
                rating = p.Rating,
                openingHours = p.OpeningHours,
                estimatedVisitDuration = p.EstimatedVisitDuration,
                latitude = p.Latitude,
                longitude = p.Longitude,
                navigationUrl = p.NavigationUrl
            },
            Actions = new List<TravelAssistantActionDto>
            {
                new() { Type = "open_map", Label = "Open Map", Route = p.NavigationUrl },
                new() { Type = "prompt", Label = "Find Hotels Nearby", PromptText = $"Find hotels in {discovery.CenterName}" }
            }
        }).ToList();

        var summary = discovery.Places.Count == 0
            ? $"No POIs returned near {discovery.CenterName} for category '{discovery.Category}'."
            : $"Found {discovery.Places.Count} places near {discovery.CenterName} via {discovery.Provider}: " +
              string.Join(", ", discovery.Places.Take(6).Select(p => $"{p.Name} ({p.DistanceLabel})"));

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = "hotel",
            ResultType = "nearbyPlaces",
            Data = discovery,
            Cards = cards,
            SummaryForModel = summary,
            StructuredPayloadForModel = discovery,
            QuickReplies = new List<string>
            {
                $"Find hotels in {discovery.CenterName}",
                $"Plan a 3-day trip to {discovery.CenterName}"
            }
        };
    }
}
