namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class FlightSearchCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Airline { get; set; } = string.Empty;
    public string? AirlineCode { get; set; }
    public string? FlightNumber { get; set; }
    public string Origin { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public string DepartureTime { get; set; } = string.Empty;
    public string ArrivalTime { get; set; } = string.Empty;
    public string Duration { get; set; } = string.Empty;
    public int DurationMinutes { get; set; }
    public int Stops { get; set; }
    public string? CabinClass { get; set; }
    public string? CheckInBaggage { get; set; }
    public string? CabinBaggage { get; set; }
    public decimal Fare { get; set; }
    public string Currency { get; set; } = "INR";
    public int? AvailableSeats { get; set; }
    public bool? IsRefundable { get; set; }
    public bool IsLcc { get; set; }
    public string NavigationRoute { get; set; } = "/search/flights";
}
