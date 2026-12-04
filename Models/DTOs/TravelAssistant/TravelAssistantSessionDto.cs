using System;
using System.Collections.Generic;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelAssistantSessionDto
{
    public string SessionId { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string OwnerKey { get; set; } = string.Empty;
    public int? UserId { get; set; }
    public string? GuestSessionId { get; set; }
    public string ActiveVertical { get; set; } = "general";
    public string? Origin { get; set; }
    public string? Destination { get; set; }
    public string? TravelDate { get; set; }
    public string? ReturnDate { get; set; }
    public int Adults { get; set; } = 1;
    public int Children { get; set; } = 0;
    public int Infants { get; set; } = 0;
    public int Rooms { get; set; } = 1;
    public decimal? PreferredBudget { get; set; }
    public string? PreferredTravelType { get; set; }
    public string PreferredLanguage { get; set; } = "en";
    public string? SelectedResultRef { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(60);
    public List<TravelAssistantMessageDto> Messages { get; set; } = new();
    public TravelAssistantTravelContextDto TravelContext { get; set; } = new();
}

public class TravelAssistantMessageDto
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    public string? Intent { get; set; }
    public string? Vertical { get; set; }
    public string? Language { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class TravelAssistantTravelContextDto
{
    public TravelSearchRequestDto? LastSearchCriteria { get; set; }
    public string? LastBusTraceId { get; set; }
    public string? LastBusFromCityId { get; set; }
    public string? LastBusToCityId { get; set; }
    public string? LastFlightTraceId { get; set; }
    public string? LastHotelTraceId { get; set; }
    public string? LastHotelCityId { get; set; }
    public List<BusSearchCardDto> LastBusResults { get; set; } = new();
    public List<FlightSearchCardDto> LastFlightResults { get; set; } = new();
    public List<HotelSearchCardDto> LastHotelResults { get; set; } = new();
    public Dictionary<string, StoredSupplierReferenceDto> ResultReferences { get; set; } = new();
}

public class StoredSupplierReferenceDto
{
    public string ResultRef { get; set; } = string.Empty;
    public string Vertical { get; set; } = string.Empty;
    public string? TraceId { get; set; }
    public string? ResultIndex { get; set; }
    public long? SrdvIndex { get; set; }
    public string? SrdvType { get; set; }
    public string? HotelCode { get; set; }
    public bool BpDpSeatLayout { get; set; }
    public string? Origin { get; set; }
    public string? Destination { get; set; }
    public string? OriginId { get; set; }
    public string? DestinationId { get; set; }
    public string? TravelDate { get; set; }
    public string? ReturnDate { get; set; }
    public string? CityId { get; set; }
    public int Adults { get; set; } = 1;
    public int Children { get; set; } = 0;
    public int Infants { get; set; } = 0;
    public int Rooms { get; set; } = 1;
    public string? CabinClass { get; set; }
    public string? TripType { get; set; }
    public string? DisplayTitle { get; set; }
    public string? DepartureTime { get; set; }
    public string? OperatorName { get; set; }
    public string? FlightNumber { get; set; }
    public string? HotelName { get; set; }
    public decimal Fare { get; set; }
    public List<BusPointInfoDto>? CachedBoardingPoints { get; set; }
    public List<BusPointInfoDto>? CachedDroppingPoints { get; set; }
}
