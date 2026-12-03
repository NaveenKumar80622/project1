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
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;

public class GetHotelInfoTool : ITravelAssistantTool
{
    private readonly IHotelService _hotelService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetHotelInfoTool> _logger;

    public GetHotelInfoTool(
        IHotelService hotelService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetHotelInfoTool> logger)
    {
        _hotelService = hotelService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_hotel_info";
    public string Description => "Retrieve detailed hotel description, address, facilities, nearby attractions, policies, and photos for a hotel in the current session (read-only).";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Hotel reference ID like htl_1, htl_2, or hotel name." }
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
        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "hotel");

        if (storedRef == null || string.IsNullOrWhiteSpace(storedRef.TraceId) || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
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

            var info = await _hotelService.GetHotelInfoAsync(
                storedRef.TraceId,
                storedRef.ResultIndex,
                storedRef.HotelCode ?? string.Empty).WaitAsync(timeoutCts.Token);

            sw.Stop();

            var res = info?.HotelInfoResult;
            if (res?.Error != null && res.Error.ErrorCode != 0)
            {
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "hotel",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = $"Could not fetch hotel info: {res.Error.ErrorMessage}"
                };
            }

            var details = res?.HotelDetails;
            var description = details?.Description != null && details.Description.Count > 0
                ? string.Join(" ", details.Description.SelectMany(d => d.Detail).Select(TravelAssistantToolHelpers.StripHtml))
                : TravelAssistantToolHelpers.StripHtml(info?.Description);

            var policyText = TravelAssistantToolHelpers.StripHtml(details?.HotelPolicy);
            if (string.IsNullOrWhiteSpace(policyText) && details?.PolicyAndInstruction?.Count > 0)
            {
                policyText = string.Join(" ", details.PolicyAndInstruction
                    .SelectMany(p => p.Data)
                    .SelectMany(d => d.Detail)
                    .Select(TravelAssistantToolHelpers.StripHtml)
                    .Take(5));
            }

            var facilities = details?.HotelFacilities?
                .Select(f => f.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(15)
                .ToList() ?? card?.AmenitiesPreview ?? new List<string>();

            var route = card?.NavigationRoute ?? "/search/hotels";
            var dto = new HotelDetailsCardDto
            {
                ResultRef = storedRef.ResultRef,
                HotelName = !string.IsNullOrWhiteSpace(details?.HotelName) ? details.HotelName : (card?.HotelName ?? storedRef.DisplayTitle ?? "Hotel"),
                HotelCode = details?.HotelCode ?? storedRef.HotelCode,
                StarRating = details?.StarRating > 0 ? details.StarRating : card?.StarRating,
                Address = !string.IsNullOrWhiteSpace(details?.Address) ? details.Address : (card?.Location ?? string.Empty),
                City = !string.IsNullOrWhiteSpace(details?.City) ? details.City : (card?.City ?? string.Empty),
                Description = string.IsNullOrWhiteSpace(description) ? null : (description.Length > 800 ? description[..800] + "..." : description),
                Policy = string.IsNullOrWhiteSpace(policyText) ? null : (policyText.Length > 800 ? policyText[..800] + "..." : policyText),
                Facilities = facilities,
                Attractions = details?.Attractions?.Take(8).ToList() ?? new List<string>(),
                Images = details?.Images?.Take(5).ToList() ?? new List<string>(),
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "hotel",
                ResultType = "hotelDetails",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = dto,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = $"View {dto.HotelName} on PickNBook",
                        Route = route,
                        Vertical = "hotel",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Show available rooms for {storedRef.ResultRef}",
                    "Compare with cheapest hotel",
                    "Continue on PickNBook"
                },
                SummaryForModel = $"Retrieved hotel details for {dto.HotelName} ({dto.Address}): {dto.Facilities.Count} facilities listed.",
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
                SummaryForModel = "Hotel info request timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetHotelInfo failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Could not fetch hotel details from the supplier right now."
            };
        }
    }
}
