using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;

/// <summary>
/// Strictly READ-ONLY flight seat map viewer. Never holds or books seats.
/// </summary>
public class GetFlightSeatMapReadOnlyTool : ITravelAssistantTool
{
    private readonly ISrdvFlightService _flightService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetFlightSeatMapReadOnlyTool> _logger;

    public GetFlightSeatMapReadOnlyTool(
        ISrdvFlightService flightService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetFlightSeatMapReadOnlyTool> logger)
    {
        _flightService = flightService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_flight_seat_map";
    public string Description => "Fetch a read-only cabin seat map and seat fees for a flight in the current session. Never holds or books seats.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Flight reference ID like flt_1 or flt_2." }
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
        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "flight");

        if (storedRef == null || !long.TryParse(storedRef.TraceId, out var traceId) || traceId <= 0 || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "INVALID_RESULT_REF",
                SummaryForModel = "No matching flight found in session. Please search flights first."
            };
        }

        session.SelectedResultRef = storedRef.ResultRef;
        var card = session.TravelContext.LastFlightResults.FirstOrDefault(f => f.ResultRef == storedRef.ResultRef);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            var targetIdx = storedRef.ResultIndex.Contains(',')
                ? storedRef.ResultIndex.Split(',')[0].Trim()
                : storedRef.ResultIndex;

            var rawJson = await _flightService.GetSeatMapRawAsync(new AirFareRuleRequestDto
            {
                EndUserIp = "127.0.0.1",
                SrdvType = storedRef.SrdvType ?? string.Empty,
                SrdvIndex = storedRef.SrdvIndex?.ToString() ?? string.Empty,
                TraceId = traceId,
                ResultIndex = targetIdx
            }).WaitAsync(timeoutCts.Token);

            sw.Stop();

            var seats = ParseFlightSeats(rawJson);
            var availCount = seats.Count(s => s.IsAvailable);
            var route = card?.NavigationRoute ?? "/search/flights";

            var dto = new FlightSeatMapCardDto
            {
                ResultRef = storedRef.ResultRef,
                Airline = card?.Airline ?? storedRef.DisplayTitle ?? "Flight",
                ReadOnly = true,
                TotalSeats = seats.Count,
                AvailableSeats = availCount,
                Seats = seats,
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "flight",
                ResultType = "flightSeatMap",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = dto,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = "Select Seat on PickNBook",
                        Route = route,
                        Vertical = "flight",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Check fare quote for {storedRef.ResultRef}",
                    "Continue on PickNBook"
                },
                SummaryForModel = seats.Count > 0
                    ? $"Read-only seat map for {dto.Airline}: {availCount} of {seats.Count} seats currently open."
                    : $"Airline seat map is currently unavailable in preview for {dto.Airline}; seat selection is shown during PickNBook checkout.",
                StructuredPayloadForModel = new
                {
                    dto.ResultRef,
                    dto.Airline,
                    dto.ReadOnly,
                    dto.TotalSeats,
                    dto.AvailableSeats,
                    sampleAvailableSeats = seats.Where(s => s.IsAvailable).Take(12)
                }
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SUPPLIER_TIMEOUT",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Flight seat map request timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetFlightSeatMap failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Could not fetch flight seat map from the supplier right now."
            };
        }
    }

    private static List<FlightSeatItemDto> ParseFlightSeats(string rawJson)
    {
        var seats = new List<FlightSeatItemDto>();
        var root = JsonNode.Parse(rawJson);
        if (root == null) return seats;

        void Traverse(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj.ContainsKey("SeatNo") || obj.ContainsKey("Code"))
                {
                    var code = obj["Code"]?.ToString()?.Trim() ?? string.Empty;
                    var rowNo = obj["RowNo"]?.ToString()?.Trim() ?? string.Empty;
                    var seatNo = obj["SeatNo"]?.ToString()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(seatNo))
                    {
                        var availRaw = obj["AvailablityType"]?.ToString() ?? obj["AvailabilityType"]?.ToString() ?? "1";
                        bool isAvail = availRaw == "1" || availRaw.Equals("Open", StringComparison.OrdinalIgnoreCase) || availRaw.Equals("Available", StringComparison.OrdinalIgnoreCase);
                        decimal.TryParse(obj["Price"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var price);

                        seats.Add(new FlightSeatItemDto
                        {
                            SeatCode = string.IsNullOrWhiteSpace(code) ? $"{rowNo}{seatNo}" : code,
                            RowNo = rowNo,
                            SeatNo = seatNo,
                            IsAvailable = isAvail,
                            SeatType = obj["SeatType"]?.ToString() ?? "Standard",
                            Price = price,
                            Currency = "INR"
                        });
                        return;
                    }
                }
                foreach (var kv in obj)
                {
                    Traverse(kv.Value);
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    Traverse(item);
                }
            }
        }

        Traverse(root);
        return seats.Take(120).ToList();
    }
}
