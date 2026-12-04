using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Orchestrates multi-turn Gemini function calling against strictly allowlisted read-only travel tools.
/// Limits tool iterations, prevents infinite loops, and enforces structured backend-validated responses.
/// </summary>
public class TravelAssistantOrchestrator : ITravelAssistantOrchestrator
{
    private readonly IGeminiTravelAssistantClient _geminiClient;
    private readonly TravelAssistantFunctionRegistry _registry;
    private readonly ITravelAssistantKnowledgeProvider _knowledge;
    private readonly ITravelAssistantAnalyticsService _analytics;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantOrchestrator> _logger;

    public TravelAssistantOrchestrator(
        IGeminiTravelAssistantClient geminiClient,
        TravelAssistantFunctionRegistry registry,
        ITravelAssistantKnowledgeProvider knowledge,
        ITravelAssistantAnalyticsService analytics,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantOrchestrator> logger)
    {
        _geminiClient = geminiClient;
        _registry = registry;
        _knowledge = knowledge;
        _analytics = analytics;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<TravelAssistantResponseDto> OrchestrateAsync(
        TravelAssistantRequestDto request,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var todayIst = TravelAssistantToolHelpers.TodayIst();
        var maxToolCalls = Math.Clamp(_settings.MaxFunctionCallsPerTurn, 1, 8);
        var maxGeminiRequests = Math.Clamp(_settings.MaxGeminiRequestsPerTurn, 1, 12);

        var systemInstruction = _knowledge.BuildSystemInstruction(
            todayIst,
            session,
            request.CurrentPath,
            request.ActiveVertical,
            request.IsVoiceInput);

        var contents = BuildConversationContents(request, session);
        var declarations = _registry.BuildGeminiFunctionDeclarations();
        var allowedNames = _registry.RegisteredToolNames.ToList();

        int totalGeminiMs = 0;
        int totalSupplierMs = 0;
        int callsExecuted = 0;
        int geminiRequestsUsed = 0;
        var executedCallSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        TravelAssistantToolExecutionResult? primaryToolResult = null;
        var collectedActions = new List<TravelAssistantActionDto>();
        var collectedCards = new List<TravelAssistantStructuredCardDto>();
        var collectedQuickReplies = new List<string>();
        string? finalReply = null;
        string resolvedIntent = "general";
        string resolvedVertical = string.IsNullOrWhiteSpace(session.ActiveVertical) ? "general" : session.ActiveVertical;

        for (int step = 0; step <= maxToolCalls && geminiRequestsUsed < maxGeminiRequests; step++)
        {
            var forceNoTools = step == maxToolCalls || callsExecuted >= maxToolCalls || (geminiRequestsUsed + 1 >= maxGeminiRequests);
            var remainingBudget = Math.Max(1, maxGeminiRequests - geminiRequestsUsed);

            var turnResult = await _geminiClient.GenerateTurnAsync(new GeminiTurnRequest
            {
                SystemInstruction = systemInstruction,
                Contents = contents,
                Tools = declarations,
                AllowedFunctionNames = allowedNames,
                ForceNoTools = forceNoTools,
                MaxRequestsBudget = remainingBudget
            }, cancellationToken);

            totalGeminiMs += turnResult.LatencyMs;
            geminiRequestsUsed += Math.Max(1, turnResult.RequestsExecuted);

            if (!turnResult.Success)
            {
                return BuildAiErrorResponse(session, turnResult, totalGeminiMs, totalSupplierMs, callsExecuted);
            }

            if (turnResult.FunctionCalls.Count == 0 || forceNoTools)
            {
                finalReply = turnResult.Text;
                break;
            }

            if (turnResult.ModelContent != null)
            {
                contents.Add(turnResult.ModelContent);
            }

            var responseParts = new List<Part>();

            foreach (var fc in turnResult.FunctionCalls)
            {
                if (callsExecuted >= maxToolCalls)
                {
                    responseParts.Add(BuildFunctionResponsePart(fc.Name, fc.Id, new
                    {
                        success = false,
                        errorCode = "TOOL_BUDGET_EXCEEDED",
                        message = "Tool call budget reached for this turn. Summarize findings gathered so far for the customer."
                    }));
                    continue;
                }

                var signature = $"{fc.Name}:{CanonicalizeJson(fc.Arguments)}";
                if (!executedCallSignatures.Add(signature))
                {
                    callsExecuted++;
                    responseParts.Add(BuildFunctionResponsePart(fc.Name, fc.Id, new
                    {
                        success = false,
                        errorCode = "DUPLICATE_TOOL_CALL_PREVENTED",
                        message = "This exact function call was already executed in this turn. Use the previous tool result."
                    }));
                    continue;
                }

                callsExecuted++;
                var toolExec = await _registry.ExecuteApprovedToolAsync(fc.Name, fc.Arguments, session, cancellationToken);
                totalSupplierMs += toolExec.SupplierLatencyMs;

                if (toolExec.Success)
                {
                    if (toolExec.ResultType != "none")
                    {
                        var isSupplementary = toolExec.ResultType is "navigation" or "faq";
                        var hasRichPrimary = primaryToolResult != null && primaryToolResult.ResultType is not ("none" or "navigation" or "faq");
                        if (!isSupplementary || !hasRichPrimary)
                        {
                            primaryToolResult = toolExec;
                            resolvedVertical = toolExec.Vertical;
                        }
                    }
                    if (toolExec.Actions.Count > 0) collectedActions.AddRange(toolExec.Actions);
                    if (toolExec.Cards != null && toolExec.Cards.Count > 0) collectedCards.AddRange(toolExec.Cards);
                    if (toolExec.QuickReplies.Count > 0) collectedQuickReplies = toolExec.QuickReplies;
                    if (resolvedIntent == "general" || !IsSecondaryIntent(fc.Name))
                    {
                        resolvedIntent = MapToolToIntent(fc.Name);
                    }
                }
                else
                {
                    await TrackToolFailureSafeAsync(fc.Name, toolExec, session);
                }

                responseParts.Add(BuildFunctionResponsePart(fc.Name, fc.Id, new
                {
                    success = toolExec.Success,
                    errorCode = toolExec.ErrorCode,
                    vertical = toolExec.Vertical,
                    resultType = toolExec.ResultType,
                    summary = toolExec.SummaryForModel,
                    payload = toolExec.StructuredPayloadForModel
                }));
            }

            if (responseParts.Count > 0)
            {
                contents.Add(new Content
                {
                    Role = "user",
                    Parts = responseParts
                });
            }
        }

        if (string.IsNullOrWhiteSpace(finalReply))
        {
            finalReply = primaryToolResult != null && !string.IsNullOrWhiteSpace(primaryToolResult.SummaryForModel)
                ? primaryToolResult.SummaryForModel
                : "How can I help you discover buses, flights, or hotels on Pick&Book today?";
        }

        if (primaryToolResult != null && primaryToolResult.ResultType is "busSearchResults" or "flightSearchResults" or "hotelSearchResults")
        {
            await TrackSearchAnalyticsSafeAsync(primaryToolResult, session, totalGeminiMs);
        }
        else if (primaryToolResult?.ResultType == "comparison")
        {
            await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
            {
                EventType = "comparison",
                Vertical = primaryToolResult.Vertical,
                ConversationId = session.ConversationId,
                Language = session.PreferredLanguage,
                GeminiLatencyMs = totalGeminiMs,
                Success = true
            }, cancellationToken);
        }

        var resultCount = CountResultItems(primaryToolResult?.Data);
        if (collectedQuickReplies.Count == 0)
        {
            collectedQuickReplies = _knowledge.GetStarterPrompts(session.PreferredLanguage).Take(3).ToList();
        }

        string? disclaimer = resolvedIntent is "search" or "compare" or "details"
            ? "Live fares, seat availability, and supplier policies are verified read-only. Complete your booking on Pick&Book's official checkout page."
            : (resolvedIntent == "faq" ? "General policy overview only; exact cancellation charges depend on the selected operator, airline, or hotel fare rules." : null);

        var finalCards = collectedCards.Count > 0
            ? collectedCards.Take(10).ToList()
            : BuildFallbackStructuredCards(primaryToolResult);

        return new TravelAssistantResponseDto
        {
            Success = true,
            HttpStatusCode = 200,
            ConversationId = session.ConversationId,
            Reply = finalReply.Trim(),
            Intent = resolvedIntent,
            Vertical = resolvedVertical,
            Language = session.PreferredLanguage,
            ResultType = primaryToolResult?.ResultType ?? "none",
            Data = primaryToolResult?.Data ?? Array.Empty<object>(),
            Cards = finalCards,
            Actions = collectedActions,
            QuickReplies = collectedQuickReplies,
            Disclaimer = disclaimer,
            Metadata = new TravelAssistantResponseMetadataDto
            {
                ResultCount = resultCount,
                FunctionCallsExecuted = callsExecuted,
                GeminiLatencyMs = totalGeminiMs,
                SupplierLatencyMs = totalSupplierMs > 0 ? totalSupplierMs : null,
                ReadOnlyMode = true
            }
        };
    }

    private List<Content> BuildConversationContents(TravelAssistantRequestDto request, TravelAssistantSessionDto session)
    {
        var contents = new List<Content>();
        var maxHist = Math.Clamp(_settings.MaxConversationHistory, 0, 30);

        if (session.Messages != null && maxHist > 0)
        {
            foreach (var msg in session.Messages.TakeLast(maxHist))
            {
                if (string.IsNullOrWhiteSpace(msg.Content)) continue;
                var role = msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ||
                           msg.Role.Equals("model", StringComparison.OrdinalIgnoreCase)
                    ? "model"
                    : "user";

                contents.Add(new Content
                {
                    Role = role,
                    Parts = new List<Part> { new() { Text = msg.Content } }
                });
            }
        }

        var normalizedQuery = TravelAssistantSafetyService.NormalizeColloquialTravelQuery(request.Message);
        var userText = string.IsNullOrWhiteSpace(normalizedQuery)
            ? request.Message.Trim()
            : normalizedQuery;
        if (!string.IsNullOrWhiteSpace(request.SelectedResultRef))
        {
            userText += $"\n[Selected result reference: {request.SelectedResultRef.Trim()}]";
        }
        if (request.Filters != null)
        {
            userText += $"\n[Explicit filters requested: {JsonSerializer.Serialize(request.Filters)}]";
        }

        contents.Add(new Content
        {
            Role = "user",
            Parts = new List<Part> { new() { Text = userText } }
        });

        return contents;
    }

    private static Part BuildFunctionResponsePart(string name, string? id, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(json) ?? new Dictionary<string, object>();

        return new Part
        {
            FunctionResponse = new FunctionResponse
            {
                Id = id,
                Name = name,
                Response = dict
            }
        };
    }

    private static bool IsSecondaryIntent(string toolName) =>
        toolName is "build_travel_navigation" or "search_travel_faq";

    private static List<TravelAssistantStructuredCardDto> BuildFallbackStructuredCards(TravelAssistantToolExecutionResult? result)
    {
        var cards = new List<TravelAssistantStructuredCardDto>();
        if (result == null) return cards;

        switch (result.ResultType)
        {
            case "busSearchResults" when result.Data is IEnumerable<BusSearchCardDto> buses:
                foreach (var b in buses.Take(6))
                {
                    cards.Add(new TravelAssistantStructuredCardDto
                    {
                        CardType = "bus_result",
                        Title = b.OperatorName,
                        Subtitle = b.BusType,
                        Data = new
                        {
                            resultRef = b.ResultRef,
                            operatorName = b.OperatorName,
                            busType = b.BusType,
                            origin = b.Origin,
                            destination = b.Destination,
                            travelDate = b.TravelDate,
                            departureTime = b.DepartureTime,
                            arrivalTime = b.ArrivalTime,
                            duration = b.Duration,
                            fareInr = b.Fare,
                            availableSeats = b.AvailableSeats,
                            boardingPointsCount = b.BoardingPointsPreview?.Count ?? 0,
                            droppingPointsCount = b.DroppingPointsPreview?.Count ?? 0
                        },
                        Actions = new List<TravelAssistantActionDto>
                        {
                            new()
                            {
                                Type = "navigate",
                                Label = "Select Seat",
                                Route = b.NavigationRoute,
                                Vertical = "bus",
                                ResultRef = b.ResultRef
                            },
                            new()
                            {
                                Type = "prompt",
                                Label = "View Points & Policy",
                                PromptText = $"Show boarding points and seat layout for {b.ResultRef}"
                            }
                        }
                    });
                }
                break;

            case "flightSearchResults" when result.Data is IEnumerable<FlightSearchCardDto> flights:
                foreach (var f in flights.Take(6))
                {
                    var stopsLabel = f.Stops == 0 ? "Non-stop" : (f.Stops == 1 ? "1 Stop" : $"{f.Stops} Stops");
                    cards.Add(new TravelAssistantStructuredCardDto
                    {
                        CardType = "flight_result",
                        Title = f.Airline,
                        Subtitle = $"{f.FlightNumber} · {stopsLabel}",
                        Data = new
                        {
                            resultRef = f.ResultRef,
                            airline = f.Airline,
                            flightNumber = f.FlightNumber,
                            stopsLabel,
                            origin = f.Origin,
                            destination = f.Destination,
                            departureTime = f.DepartureTime,
                            arrivalTime = f.ArrivalTime,
                            durationLabel = f.Duration,
                            baggage = !string.IsNullOrWhiteSpace(f.CheckInBaggage) ? f.CheckInBaggage : "Standard",
                            fareInr = f.Fare,
                            availableSeats = f.AvailableSeats
                        },
                        Actions = new List<TravelAssistantActionDto>
                        {
                            new()
                            {
                                Type = "navigate",
                                Label = "Select Flight",
                                Route = f.NavigationRoute,
                                Vertical = "flight",
                                ResultRef = f.ResultRef
                            },
                            new()
                            {
                                Type = "prompt",
                                Label = "Fare Rules & Quote",
                                PromptText = $"Check live fare rules and baggage for {f.ResultRef}"
                            }
                        }
                    });
                }
                break;

            case "hotelSearchResults" when result.Data is IEnumerable<HotelSearchCardDto> hotels:
                foreach (var h in hotels.Take(6))
                {
                    cards.Add(new TravelAssistantStructuredCardDto
                    {
                        CardType = "hotel_result",
                        Title = h.HotelName,
                        Subtitle = $"{h.StarRating?.ToString("0.#") ?? "-"}★ · {h.Location}",
                        Data = new
                        {
                            resultRef = h.ResultRef,
                            hotelName = h.HotelName,
                            rating = h.StarRating,
                            location = !string.IsNullOrWhiteSpace(h.Location) ? h.Location : h.City,
                            roomCategory = h.RoomCategorySummary ?? "Standard Room",
                            policy = h.FreeCancellation == true ? "Free cancellation available" : (h.CancellationPolicySummary ?? "See policy"),
                            priceInr = h.Price,
                            perNightInr = h.PricePerNight ?? h.Price,
                            imageUrl = h.ImageUrl,
                            amenities = h.AmenitiesPreview ?? new List<string>()
                        },
                        Actions = new List<TravelAssistantActionDto>
                        {
                            new()
                            {
                                Type = "navigate",
                                Label = "View Rooms",
                                Route = h.NavigationRoute,
                                Vertical = "hotel",
                                ResultRef = h.ResultRef
                            },
                            new()
                            {
                                Type = "prompt",
                                Label = "Hotel Details",
                                PromptText = $"Show room options and amenities for {h.ResultRef}"
                            }
                        }
                    });
                }
                break;

            case "navigation" when result.Actions != null && result.Actions.Count > 0:
                cards.Add(new TravelAssistantStructuredCardDto
                {
                    CardType = "search_link",
                    Title = "Open Pick&Book Page",
                    Subtitle = result.SummaryForModel,
                    Actions = result.Actions.Take(2).ToList()
                });
                break;

            case "faq" when !string.IsNullOrWhiteSpace(result.SummaryForModel):
                cards.Add(new TravelAssistantStructuredCardDto
                {
                    CardType = "faq_answer",
                    Title = "Pick&Book Support & Policy",
                    Subtitle = "Verified travel help",
                    Data = new
                    {
                        question = "Policy Information",
                        answer = result.SummaryForModel
                    }
                });
                break;
        }

        return cards;
    }

    private static string CanonicalizeJson(JsonElement el)
    {
        try
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                var ordered = el.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => $"{JsonSerializer.Serialize(p.Name)}:{CanonicalizeJson(p.Value)}");
                return "{" + string.Join(",", ordered) + "}";
            }
            if (el.ValueKind == JsonValueKind.Array)
            {
                return "[" + string.Join(",", el.EnumerateArray().Select(CanonicalizeJson)) + "]";
            }
            return el.GetRawText();
        }
        catch
        {
            return el.GetRawText();
        }
    }

    private static string MapToolToIntent(string toolName) => toolName switch
    {
        "search_buses" or "search_flights" or "search_hotels" or "recheck_hotel_availability" => "search",
        "filter_stored_results" => "refine",
        "compare_travel_options" => "compare",
        "get_bus_details" or "get_bus_seat_layout" or "get_flight_fare_quote" or "get_flight_fare_rules" or "get_flight_seat_map" or "get_hotel_info" or "get_hotel_rooms" => "details",
        "build_travel_navigation" => "navigate",
        "search_travel_faq" => "faq",
        "get_offers_and_coupons" => "offers",
        "validate_coupon" => "coupon",
        "get_my_bookings" => "bookings",
        "check_refund_status" => "refund",
        "find_nearby_places" => "nearby",
        "plan_trip_itinerary" => "itinerary",
        _ => "general"
    };

    private static int CountResultItems(object? data) => data switch
    {
        null => 0,
        System.Collections.ICollection col => col.Count,
        TravelComparisonDto comp => comp.Items.Count,
        BusSeatLayoutCardDto busLayout => busLayout.Seats.Count,
        FlightSeatMapCardDto fltMap => fltMap.Seats.Count,
        HotelRoomsCardDto rooms => rooms.Rooms.Count,
        _ => 1
    };

    private async Task TrackToolFailureSafeAsync(string toolName, TravelAssistantToolExecutionResult result, TravelAssistantSessionDto session)
    {
        try
        {
            var isSearchTool = toolName.StartsWith("search_", StringComparison.OrdinalIgnoreCase);
            await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
            {
                EventType = isSearchTool ? "search_failure" : "tool_failure",
                Vertical = result.Vertical,
                ConversationId = session.ConversationId,
                Language = session.PreferredLanguage,
                SupplierLatencyMs = result.SupplierLatencyMs,
                Success = false,
                ErrorCode = result.ErrorCode,
                SafeMetadataJson = JsonSerializer.Serialize(new { toolName })
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipped tool failure analytics.");
        }
    }

    private async Task TrackSearchAnalyticsSafeAsync(TravelAssistantToolExecutionResult result, TravelAssistantSessionDto session, int geminiMs)
    {
        var eventType = result.Vertical switch
        {
            "bus" => "bus_search",
            "flight" => "flight_search",
            "hotel" => "hotel_search",
            _ => "search"
        };

        await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
        {
            EventType = eventType,
            Vertical = result.Vertical,
            ConversationId = session.ConversationId,
            Language = session.PreferredLanguage,
            GeminiLatencyMs = geminiMs,
            SupplierLatencyMs = result.SupplierLatencyMs,
            Success = true
        });
    }

    private static TravelAssistantResponseDto BuildAiErrorResponse(
        TravelAssistantSessionDto session,
        GeminiTurnResult turnResult,
        int geminiMs,
        int supplierMs,
        int callsExecuted)
    {
        var httpStatus = turnResult.StatusCode switch
        {
            HttpStatusCode.ServiceUnavailable => 503,
            HttpStatusCode.TooManyRequests => 429,
            HttpStatusCode.GatewayTimeout => 504,
            _ => 502
        };

        var userMessage = turnResult.ErrorCode switch
        {
            "AI_KEY_MISSING" => "The new AI Travel Assistant is not configured with an API key yet.",
            "AI_TIMEOUT" => "The AI assistant timed out while responding. Please try again.",
            "AI_RATE_LIMIT" => "The AI service is temporarily busy. Please wait a moment and try again.",
            _ => "Unable to complete your AI request right now. Please try again or use Pick&Book search directly."
        };

        return new TravelAssistantResponseDto
        {
            Success = false,
            HttpStatusCode = httpStatus,
            ErrorCode = turnResult.ErrorCode ?? "AI_UPSTREAM_ERROR",
            ConversationId = session.ConversationId,
            Intent = "error",
            Vertical = session.ActiveVertical,
            Language = session.PreferredLanguage,
            Reply = userMessage,
            Actions = new()
            {
                new TravelAssistantActionDto { Type = "navigate", Label = "Search Buses", Route = "/?tab=buses", Vertical = "bus" },
                new TravelAssistantActionDto { Type = "navigate", Label = "Search Flights", Route = "/?tab=flights", Vertical = "flight" },
                new TravelAssistantActionDto { Type = "navigate", Label = "Search Hotels", Route = "/?tab=hotels", Vertical = "hotel" }
            },
            Metadata = new TravelAssistantResponseMetadataDto
            {
                FunctionCallsExecuted = callsExecuted,
                GeminiLatencyMs = geminiMs,
                SupplierLatencyMs = supplierMs > 0 ? supplierMs : null,
                ReadOnlyMode = true
            }
        };
    }
}
