using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;

/// <summary>
/// Strictly READ-ONLY hotel room & policy viewer. Never calls BlockRoom or BookRoom.
/// </summary>
public class GetHotelRoomsTool : ITravelAssistantTool
{
    private readonly IHotelService _hotelService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetHotelRoomsTool> _logger;

    public GetHotelRoomsTool(
        IHotelService hotelService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetHotelRoomsTool> logger)
    {
        _hotelService = hotelService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_hotel_rooms";
    public string Description => "Retrieve available hotel room options, meal plans, capacities, pricing, and cancellation deadlines for a hotel in the current session (read-only, never blocks rooms).";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Hotel reference ID like htl_1 or htl_2." },
            ["freeCancellationOnly"] = new() { Type = Type.Boolean, Description = "Optional filter for refundable rooms only." },
            ["maxPrice"] = new() { Type = Type.Number, Description = "Optional max room total price in INR." }
        },
        Required = new List<string> { "resultRef" }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var rawRef = TravelAssistantToolHelpers.GetString(arguments, "resultRef");
        var freeCancelOnly = TravelAssistantToolHelpers.GetBool(arguments, "freeCancellationOnly");
        var maxPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "maxPrice");

        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "hotel");
        if (storedRef == null || !long.TryParse(storedRef.TraceId, out var traceId) || traceId <= 0 || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "INVALID_RESULT_REF",
                SummaryForModel = "No matching hotel found in session. Please search hotels first."
            };
        }

        session.SelectedResultRef = storedRef.ResultRef;
        var card = session.TravelContext.LastHotelResults.FirstOrDefault(h => h.ResultRef == storedRef.ResultRef);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            var roomResp = await _hotelService.GetHotelRoomAsync(traceId, storedRef.ResultIndex).WaitAsync(timeoutCts.Token);
            sw.Stop();

            var res = roomResp?.GetHotelRoomResult;
            if (res?.Error != null && res.Error.ErrorCode != 0)
            {
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "hotel",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = $"Could not fetch hotel rooms: {res.Error.ErrorMessage}"
                };
            }

            var rawRooms = res?.HotelRoomsDetails?
                .SelectMany(cat => cat.Rooms ?? new List<HotelRoomDetailItemDto>())
                .ToList() ?? new List<HotelRoomDetailItemDto>();

            var mappedRooms = new List<HotelRoomOptionDto>();
            foreach (var r in rawRooms)
            {
                decimal price = r.B2CTotalPrice > 0 ? r.B2CTotalPrice : (r.Price?.B2CTotalPrice > 0 ? r.Price.B2CTotalPrice : r.OfferedPrice);
                if (price <= 0 && r.OptionTotalPrice > 0) price = r.OptionTotalPrice;
                if (maxPrice.HasValue && maxPrice.Value > 0 && price > maxPrice.Value) continue;
                if (freeCancelOnly == true && !r.FullRefundAllowed) continue;

                var policySummary = r.FullRefundAllowed
                    ? (!string.IsNullOrWhiteSpace(r.LastCancellationDate) ? $"Free cancellation until {r.LastCancellationDate}" : "Free cancellation available")
                    : "Check cancellation slab";
                if (r.CancellationPolicies != null && r.CancellationPolicies.Count > 0)
                {
                    var firstP = r.CancellationPolicies[0];
                    policySummary += $" (charge {firstP.Charge} {firstP.Currency} from {firstP.FromDate})";
                }

                mappedRooms.Add(new HotelRoomOptionDto
                {
                    RoomIndex = r.RoomIndex,
                    RoomName = !string.IsNullOrWhiteSpace(r.RoomTypeName) ? r.RoomTypeName : r.RoomTypeCategory,
                    MealBasis = string.IsNullOrWhiteSpace(r.MealBasis) ? null : r.MealBasis,
                    BedTypes = string.IsNullOrWhiteSpace(r.BedTypes) ? null : r.BedTypes,
                    AdultCount = r.AdultCount > 0 ? r.AdultCount : storedRef.Adults,
                    ChildCount = r.ChildCount,
                    TotalPrice = Math.Round(price, 2),
                    Currency = "INR",
                    FullRefundAllowed = r.FullRefundAllowed,
                    LastCancellationDate = string.IsNullOrWhiteSpace(r.LastCancellationDate) ? null : r.LastCancellationDate,
                    CancellationPolicyText = policySummary,
                    Amenities = r.Amenities?.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Take(6).ToList() ?? new List<string>()
                });
            }

            if (card != null && mappedRooms.Count > 0)
            {
                card.FreeCancellation = mappedRooms.Any(x => x.FullRefundAllowed);
                var meals = mappedRooms.Select(x => x.MealBasis).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().Take(2).ToList();
                if (meals.Count > 0) card.MealPlan = string.Join(", ", meals);
            }

            var route = card?.NavigationRoute ?? "/search/hotels";
            var dto = new HotelRoomsCardDto
            {
                ResultRef = storedRef.ResultRef,
                HotelName = card?.HotelName ?? storedRef.DisplayTitle ?? "Hotel",
                ReadOnly = true,
                IsUnderCancellationAllowed = res?.IsUnderCancellationAllowed ?? mappedRooms.Any(r => r.FullRefundAllowed),
                Rooms = mappedRooms.OrderBy(r => r.TotalPrice).Take(12).ToList(),
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "hotel",
                ResultType = "hotelRooms",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = dto,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = $"Select Room on PickNBook ({dto.HotelName})",
                        Route = route,
                        Vertical = "hotel",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Hotel details for {storedRef.ResultRef}",
                    "Continue on PickNBook"
                },
                SummaryForModel = $"Found {dto.Rooms.Count} available room option(s) for {dto.HotelName}.",
                StructuredPayloadForModel = dto
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "SUPPLIER_TIMEOUT",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Hotel rooms request timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetHotelRooms failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Could not fetch hotel room options from the supplier right now."
            };
        }
    }
}
