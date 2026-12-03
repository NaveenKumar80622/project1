using System.ComponentModel.DataAnnotations;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelSearchRequestDto
{
    public string Vertical { get; set; } = "bus";
    public string? Origin { get; set; }
    public string? Destination { get; set; }
    public string? TravelDate { get; set; }
    public string? ReturnDate { get; set; }
    public string? TripType { get; set; } = "oneWay";
    public string? DeparturePeriod { get; set; }
    public string? BusType { get; set; }
    public string? SeatType { get; set; }
    public string? CabinClass { get; set; }
    public int Adults { get; set; } = 1;
    public int Children { get; set; } = 0;
    public int Infants { get; set; } = 0;
    public int Rooms { get; set; } = 1;
    public decimal? MaxPrice { get; set; }
    public decimal? MinRating { get; set; }
    public bool? NonStopOnly { get; set; }
    public bool? FreeCancellationOnly { get; set; }
    public string? AirlineFilter { get; set; }
    public string? MealPlan { get; set; }
    public string? LocationArea { get; set; }
    public string? ArriveBeforeTime { get; set; }
}

public class TravelSearchFilterDto
{
    public decimal? MaxPrice { get; set; }
    public decimal? MinPrice { get; set; }

    [MaxLength(24)]
    public string? DeparturePeriod { get; set; } // morning | afternoon | evening | night

    [MaxLength(16)]
    public string? ArriveBeforeTime { get; set; } // HH:mm

    public bool? IsAc { get; set; }
    public bool? IsSleeper { get; set; }
    public bool? IsSeater { get; set; }

    [MaxLength(64)]
    public string? Airline { get; set; }

    public bool? NonStopOnly { get; set; }
    public double? MinStarRating { get; set; }
    public bool? FreeCancellationOnly { get; set; }

    [MaxLength(48)]
    public string? MealPlan { get; set; }

    [MaxLength(80)]
    public string? LocationKeyword { get; set; }

    [MaxLength(80)]
    public string? OperatorKeyword { get; set; }

    [MaxLength(32)]
    public string? SortBy { get; set; } // price_asc | price_desc | duration_asc | rating_desc | departure_asc
}
