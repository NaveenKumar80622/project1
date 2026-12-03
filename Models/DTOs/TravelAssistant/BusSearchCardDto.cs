using System.Collections.Generic;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class BusSearchCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string OperatorName { get; set; } = string.Empty;
    public string BusType { get; set; } = string.Empty;
    public bool? IsAc { get; set; }
    public bool? IsSleeper { get; set; }
    public bool? IsSeater { get; set; }
    public string Origin { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public string TravelDate { get; set; } = string.Empty;
    public string DepartureTime { get; set; } = string.Empty;
    public string ArrivalTime { get; set; } = string.Empty;
    public string? Duration { get; set; }
    public int? DurationMinutes { get; set; }
    public decimal Fare { get; set; }
    public string Currency { get; set; } = "INR";
    public int? AvailableSeats { get; set; }
    public List<string> BoardingPointsPreview { get; set; } = new();
    public List<string> DroppingPointsPreview { get; set; } = new();
    public string? CancellationSummary { get; set; }
    public string NavigationRoute { get; set; } = "/search/buses";
}
