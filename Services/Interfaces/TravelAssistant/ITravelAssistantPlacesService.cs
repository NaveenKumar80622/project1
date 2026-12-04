using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public interface ITravelAssistantPlacesService
{
    Task<TravelAssistantNearbyPlacesResult> DiscoverNearbyPlacesAsync(
        string? destination,
        double? latitude,
        double? longitude,
        string? category,
        int radiusKm,
        CancellationToken cancellationToken = default);
}

public class TravelAssistantNearbyPlacesResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string CenterName { get; set; } = string.Empty;
    public double? CenterLatitude { get; set; }
    public double? CenterLongitude { get; set; }
    public int RadiusKm { get; set; }
    public string Category { get; set; } = "all";
    public List<TravelAssistantPlaceItem> Places { get; set; } = new();
}

public class TravelAssistantPlaceItem
{
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public double DistanceKm { get; set; }
    public string DistanceLabel { get; set; } = string.Empty;
    public string? Description { get; set; }
    public double? Rating { get; set; }
    public string? OpeningHours { get; set; }
    public string EstimatedVisitDuration { get; set; } = "1-2 hours";
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? NavigationUrl { get; set; }
}
