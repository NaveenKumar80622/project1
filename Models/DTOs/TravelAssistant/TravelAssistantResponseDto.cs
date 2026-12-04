using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelAssistantSupportPrefillDto
{
    public string Subject { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public class TravelAssistantResponseMetadataDto
{
    public int ResultCount { get; set; }
    public int FunctionCallsExecuted { get; set; }
    public int? GeminiLatencyMs { get; set; }
    public int? SupplierLatencyMs { get; set; }
    public string? TraceId { get; set; }
    public bool ReadOnlyMode { get; set; } = true;
}

public class TravelAssistantStructuredCardDto
{
    public string CardType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public object? Data { get; set; }
    public List<TravelAssistantActionDto> Actions { get; set; } = new();
}

public class TravelAssistantResponseDto
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string Reply { get; set; } = string.Empty;
    public string Intent { get; set; } = "general";
    public string Vertical { get; set; } = "general";
    public string Language { get; set; } = "en";
    public string ResultType { get; set; } = "none";

    /// <summary>
    /// Typed result payload (BusSearchCardDto[], FlightSearchCardDto[], HotelSearchCardDto[],
    /// TravelComparisonDto, BusDetailsCardDto, BusSeatLayoutCardDto, FlightFareQuoteCardDto,
    /// FlightFareRulesCardDto, FlightSeatMapCardDto, HotelDetailsCardDto, HotelRoomsCardDto, or empty array).
    /// </summary>
    public object Data { get; set; } = System.Array.Empty<object>();

    public List<TravelAssistantStructuredCardDto> Cards { get; set; } = new();
    public List<TravelAssistantActionDto> Actions { get; set; } = new();
    public List<string> QuickReplies { get; set; } = new();
    public TravelAssistantSupportPrefillDto? SupportPrefill { get; set; }
    public string? Disclaimer { get; set; }
    public TravelAssistantResponseMetadataDto? Metadata { get; set; }

    [JsonIgnore]
    public int HttpStatusCode { get; set; } = 200;
}

public class TravelAssistantVoiceResponseDto
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string? Transcript { get; set; }
    public string? AudioBase64 { get; set; }
    public string? AudioMimeType { get; set; }
    public TravelAssistantResponseDto? AssistantResponse { get; set; }

    [JsonIgnore]
    public int HttpStatusCode { get; set; } = 200;
}
