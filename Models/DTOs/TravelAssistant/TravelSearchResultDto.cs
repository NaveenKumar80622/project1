using System.Collections.Generic;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelSearchResultDto
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string Vertical { get; set; } = string.Empty;
    public string ResultType { get; set; } = "none";
    public string? TraceId { get; set; }
    public int SupplierLatencyMs { get; set; }
    public int TotalMatchesBeforeLimit { get; set; }
    public object Data { get; set; } = System.Array.Empty<object>();
    public List<TravelAssistantActionDto> Actions { get; set; } = new();
}

public class BusDetailsCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string OperatorName { get; set; } = string.Empty;
    public string BusType { get; set; } = string.Empty;
    public string Origin { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public string TravelDate { get; set; } = string.Empty;
    public string DepartureTime { get; set; } = string.Empty;
    public string ArrivalTime { get; set; } = string.Empty;
    public decimal Fare { get; set; }
    public string Currency { get; set; } = "INR";
    public int? AvailableSeats { get; set; }
    public bool? BpDpSeatLayoutRequired { get; set; }
    public string? CancellationSummary { get; set; }
    public List<BusPointInfoDto> BoardingPoints { get; set; } = new();
    public List<BusPointInfoDto> DroppingPoints { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/buses";
}

public class BusPointInfoDto
{
    public string PointId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Location { get; set; }
    public string? Address { get; set; }
    public string? Landmark { get; set; }
    public string? Time { get; set; }
    public string? ContactNumber { get; set; }
}

public class BusSeatLayoutCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string OperatorName { get; set; } = string.Empty;
    public bool ReadOnly { get; set; } = true;
    public int TotalSeats { get; set; }
    public int AvailableSeats { get; set; }
    public int LowerDeckAvailable { get; set; }
    public int UpperDeckAvailable { get; set; }
    public decimal? MinFare { get; set; }
    public decimal? MaxFare { get; set; }
    public List<BusSeatItemDto> Seats { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/buses";
}

public class BusSeatItemDto
{
    public string SeatName { get; set; } = string.Empty;
    public string SeatType { get; set; } = string.Empty;
    public bool IsAvailable { get; set; }
    public bool IsUpper { get; set; }
    public bool IsLadiesSeat { get; set; }
    public decimal Fare { get; set; }
    public int Row { get; set; }
    public int Column { get; set; }
}

public class FlightFareQuoteCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Airline { get; set; } = string.Empty;
    public string? Origin { get; set; }
    public string? Destination { get; set; }
    public bool IsAvailable { get; set; }
    public bool IsPriceChanged { get; set; }
    public decimal BaseFare { get; set; }
    public decimal Taxes { get; set; }
    public decimal FinalFare { get; set; }
    public string Currency { get; set; } = "INR";
    public bool? IsRefundable { get; set; }
    public string? BaggageAllowance { get; set; }
    public string? CabinBaggage { get; set; }
    public List<FlightSsrOptionDto> SsrOptions { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/flights";
}

public class FlightSsrOptionDto
{
    public string Type { get; set; } = string.Empty; // Meal | Baggage
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = "INR";
}

public class FlightFareRulesCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Airline { get; set; } = string.Empty;
    public string? FareBasisCode { get; set; }
    public string? Origin { get; set; }
    public string? Destination { get; set; }
    public List<string> Rules { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/flights";
}

public class FlightSeatMapCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Airline { get; set; } = string.Empty;
    public bool ReadOnly { get; set; } = true;
    public int TotalSeats { get; set; }
    public int AvailableSeats { get; set; }
    public List<FlightSeatItemDto> Seats { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/flights";
}

public class FlightSeatItemDto
{
    public string SeatCode { get; set; } = string.Empty;
    public string RowNo { get; set; } = string.Empty;
    public string SeatNo { get; set; } = string.Empty;
    public bool IsAvailable { get; set; }
    public string SeatType { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = "INR";
}

public class HotelDetailsCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string HotelName { get; set; } = string.Empty;
    public string? HotelCode { get; set; }
    public double? StarRating { get; set; }
    public string Address { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Policy { get; set; }
    public List<string> Facilities { get; set; } = new();
    public List<string> Attractions { get; set; } = new();
    public List<string> Images { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/hotels";
}

public class HotelRoomsCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string HotelName { get; set; } = string.Empty;
    public bool ReadOnly { get; set; } = true;
    public bool IsUnderCancellationAllowed { get; set; }
    public List<HotelRoomOptionDto> Rooms { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/hotels";
}

public class HotelRoomOptionDto
{
    public string RoomIndex { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string? MealBasis { get; set; }
    public string? BedTypes { get; set; }
    public int AdultCount { get; set; }
    public int ChildCount { get; set; }
    public decimal TotalPrice { get; set; }
    public string Currency { get; set; } = "INR";
    public bool FullRefundAllowed { get; set; }
    public string? LastCancellationDate { get; set; }
    public string? CancellationPolicyText { get; set; }
    public List<string> Amenities { get; set; } = new();
}
