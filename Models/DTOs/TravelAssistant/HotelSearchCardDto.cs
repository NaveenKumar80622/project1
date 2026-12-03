using System.Collections.Generic;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class HotelSearchCardDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string HotelName { get; set; } = string.Empty;
    public string? HotelCode { get; set; }
    public string Location { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public double? StarRating { get; set; }
    public string CheckInDate { get; set; } = string.Empty;
    public string CheckOutDate { get; set; } = string.Empty;
    public int Nights { get; set; } = 1;
    public string? RoomCategorySummary { get; set; }
    public string? MealPlan { get; set; }
    public decimal Price { get; set; }
    public decimal? PricePerNight { get; set; }
    public string Currency { get; set; } = "INR";
    public string? CancellationPolicySummary { get; set; }
    public bool? FreeCancellation { get; set; }
    public string? ImageUrl { get; set; }
    public List<string> AmenitiesPreview { get; set; } = new();
    public string NavigationRoute { get; set; } = "/search/hotels";
}
