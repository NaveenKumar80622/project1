using System.Collections.Generic;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelComparisonDto
{
    public string Vertical { get; set; } = string.Empty;
    public string Metric { get; set; } = "overall";
    public string Summary { get; set; } = string.Empty;
    public string? RecommendedResultRef { get; set; }
    public string? RecommendedReason { get; set; }
    public List<TravelComparisonItemDto> Items { get; set; } = new();
}

public class TravelComparisonItemDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = "INR";
    public string? DepartureTime { get; set; }
    public string? ArrivalTime { get; set; }
    public string? Duration { get; set; }
    public int? DurationMinutes { get; set; }
    public int? Stops { get; set; }
    public double? Rating { get; set; }
    public bool? FreeCancellation { get; set; }
    public int? AvailableSeats { get; set; }
    public string? Highlights { get; set; }
    public string? NavigationRoute { get; set; }
}
