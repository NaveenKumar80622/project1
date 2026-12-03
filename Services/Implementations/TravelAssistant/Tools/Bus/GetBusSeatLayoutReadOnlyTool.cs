using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;

/// <summary>
/// Strictly READ-ONLY bus seat layout inspection tool. Never blocks or reserves seats.
/// </summary>
public class GetBusSeatLayoutReadOnlyTool : ITravelAssistantTool
{
    private readonly ISrdvBusService _busService;
    private readonly AppDbContext _dbContext;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetBusSeatLayoutReadOnlyTool> _logger;

    public GetBusSeatLayoutReadOnlyTool(
        ISrdvBusService busService,
        AppDbContext dbContext,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetBusSeatLayoutReadOnlyTool> logger)
    {
        _busService = busService;
        _dbContext = dbContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_bus_seat_layout";
    public string Description => "Fetch a read-only bus seat layout and seat prices for a bus from the current session. Does NOT block or reserve any seats.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Reference ID like bus_1 or bus_2." },
            ["boardingPointId"] = new() { Type = Type.String, Description = "Optional boarding point ID when BP-DP seat layout is required." },
            ["droppingPointId"] = new() { Type = Type.String, Description = "Optional dropping point ID when BP-DP seat layout is required." }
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
        var bpId = TravelAssistantToolHelpers.GetString(arguments, "boardingPointId");
        var dpId = TravelAssistantToolHelpers.GetString(arguments, "droppingPointId");

        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "bus");
        if (storedRef == null || string.IsNullOrWhiteSpace(storedRef.TraceId) || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "INVALID_RESULT_REF",
                SummaryForModel = "No matching bus found in the current session. Please search buses first."
            };
        }

        session.SelectedResultRef = storedRef.ResultRef;
        var card = session.TravelContext.LastBusResults.FirstOrDefault(b => b.ResultRef == storedRef.ResultRef);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            // If BP-DP seat layout is required and IDs weren't specified, resolve first valid IDs read-only
            if (storedRef.BpDpSeatLayout && (string.IsNullOrWhiteSpace(bpId) || string.IsNullOrWhiteSpace(dpId)))
            {
                if ((storedRef.CachedBoardingPoints == null || storedRef.CachedBoardingPoints.Count == 0) &&
                    (storedRef.CachedDroppingPoints == null || storedRef.CachedDroppingPoints.Count == 0))
                {
                    var bpRaw = await _busService.GetBoardingPointDetailsProxyAsync(new BusBoardingPointsProxyRequestDto
                    {
                        TraceId = storedRef.TraceId,
                        SrdvIndex = storedRef.SrdvIndex?.ToString() ?? string.Empty,
                        ResultIndex = storedRef.ResultIndex
                    }).WaitAsync(timeoutCts.Token);

                    var bpNode = JsonNode.Parse(bpRaw);
                    if (string.IsNullOrWhiteSpace(bpId))
                        bpId = FirstPointId(bpNode?["BoardingPointsDetails"] ?? bpNode?["BoardingPoints"]);
                    if (string.IsNullOrWhiteSpace(dpId))
                        dpId = FirstPointId(bpNode?["DroppingPointsDetails"] ?? bpNode?["DroppingPoints"]);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(bpId)) bpId = storedRef.CachedBoardingPoints?.FirstOrDefault()?.PointId;
                    if (string.IsNullOrWhiteSpace(dpId)) dpId = storedRef.CachedDroppingPoints?.FirstOrDefault()?.PointId;
                }
            }

            var rawSeatJson = await _busService.GetSeatLayoutProxyAsync(new BusSeatLayoutProxyRequestDto
            {
                TraceId = storedRef.TraceId,
                SrdvIndex = storedRef.SrdvIndex?.ToString() ?? string.Empty,
                ResultIndex = storedRef.ResultIndex,
                BoardingPointId = string.IsNullOrWhiteSpace(bpId) ? null : bpId,
                DroppingPointId = string.IsNullOrWhiteSpace(dpId) ? null : dpId,
                BpDpSeatLayout = storedRef.BpDpSeatLayout
            }).WaitAsync(timeoutCts.Token);

            sw.Stop();

            var seatNodes = new List<JsonNode>();
            var jsonObj = JsonNode.Parse(rawSeatJson) as JsonObject;
            if (jsonObj != null)
            {
                ExtractSeatNodes(jsonObj["Result"], seatNodes);
                ExtractSeatNodes(jsonObj["ResultUpperSeat"], seatNodes);
            }

            var (seaterMarkup, sleeperMarkup) = await LoadBusMarkupsSafeAsync(cancellationToken);
            var seats = new List<BusSeatItemDto>();

            foreach (var sn in seatNodes)
            {
                var seatName = sn["SeatName"]?.ToString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(seatName)) continue;

                var seatType = sn["SeatType"]?.ToString() ?? string.Empty;
                var isSleeper = seatType.Contains("sleeper", StringComparison.OrdinalIgnoreCase);

                decimal baseFare = 0m;
                decimal.TryParse(sn["Price"]?["BaseFare"]?.ToString(), out baseFare);
                decimal seatFare = 0m;
                decimal.TryParse(sn["SeatFare"]?.ToString(), out seatFare);

                var activeMarkup = isSleeper ? sleeperMarkup : seaterMarkup;
                decimal markupAmt = 0m;
                if (activeMarkup != null && baseFare > 0)
                {
                    markupAmt = activeMarkup.MarkupType.Equals("Percentage", StringComparison.OrdinalIgnoreCase)
                        ? baseFare * activeMarkup.Value / 100m
                        : activeMarkup.Value;
                }

                decimal finalSeatFare = baseFare > 0 ? baseFare + markupAmt : (seatFare > 0 ? seatFare + markupAmt : 0m);

                var statusStr = sn["SeatStatus"]?.ToString()?.Trim() ?? string.Empty;
                bool available = true;
                if (bool.TryParse(statusStr, out var bVal)) available = bVal;
                else if (statusStr.Equals("Booked", StringComparison.OrdinalIgnoreCase) || statusStr == "0" || statusStr.Equals("Unavailable", StringComparison.OrdinalIgnoreCase))
                    available = false;

                bool isUpper = bool.TryParse(sn["IsUpper"]?.ToString(), out var uVal) && uVal;
                bool isLadies = string.Equals(sn["IsLadiesSeat"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(sn["LadiesSeat"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase);

                int.TryParse(sn["RowNo"]?.ToString(), out var rowNo);
                int.TryParse(sn["ColumnNo"]?.ToString(), out var colNo);

                seats.Add(new BusSeatItemDto
                {
                    SeatName = seatName,
                    SeatType = seatType,
                    IsAvailable = available,
                    IsUpper = isUpper,
                    IsLadiesSeat = isLadies,
                    Fare = Math.Round(finalSeatFare, 2),
                    Row = rowNo,
                    Column = colNo
                });
            }

            var availList = seats.Where(s => s.IsAvailable).ToList();
            var route = card?.NavigationRoute
                ?? $"/search/buses?source={Uri.EscapeDataString(storedRef.Origin ?? "")}&sourceId={storedRef.OriginId}&destination={Uri.EscapeDataString(storedRef.Destination ?? "")}&destinationId={storedRef.DestinationId}&departureDate={storedRef.TravelDate}&tripType=oneway&selectionRef={Uri.EscapeDataString(storedRef.ResultRef)}";

            var layoutDto = new BusSeatLayoutCardDto
            {
                ResultRef = storedRef.ResultRef,
                OperatorName = card?.OperatorName ?? storedRef.DisplayTitle ?? "Bus",
                ReadOnly = true,
                TotalSeats = seats.Count,
                AvailableSeats = availList.Count,
                LowerDeckAvailable = availList.Count(s => !s.IsUpper),
                UpperDeckAvailable = availList.Count(s => s.IsUpper),
                MinFare = availList.Count > 0 ? availList.Min(s => s.Fare) : null,
                MaxFare = availList.Count > 0 ? availList.Max(s => s.Fare) : null,
                Seats = seats,
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "bus",
                ResultType = "busSeatLayout",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = layoutDto,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = $"Select Seat & Continue on PickNBook",
                        Route = route,
                        Vertical = "bus",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Show boarding points for {storedRef.ResultRef}",
                    "Continue on PickNBook"
                },
                SummaryForModel = $"Read-only seat layout retrieved for {layoutDto.OperatorName}: {layoutDto.AvailableSeats} of {layoutDto.TotalSeats} seats available (lower: {layoutDto.LowerDeckAvailable}, upper: {layoutDto.UpperDeckAvailable}).",
                StructuredPayloadForModel = new
                {
                    layoutDto.ResultRef,
                    layoutDto.OperatorName,
                    layoutDto.ReadOnly,
                    layoutDto.TotalSeats,
                    layoutDto.AvailableSeats,
                    layoutDto.LowerDeckAvailable,
                    layoutDto.UpperDeckAvailable,
                    layoutDto.MinFare,
                    layoutDto.MaxFare,
                    sampleAvailableSeats = availList.Take(12).Select(s => new { s.SeatName, s.SeatType, s.IsUpper, s.IsLadiesSeat, s.Fare })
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
                Vertical = "bus",
                ErrorCode = "SUPPLIER_TIMEOUT",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Bus seat layout request timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetBusSeatLayout failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Unable to retrieve bus seat layout from the supplier right now."
            };
        }
    }

    private async Task<(BusMarkupSetting? Seater, BusMarkupSetting? Sleeper)> LoadBusMarkupsSafeAsync(CancellationToken ct)
    {
        try
        {
            var active = await _dbContext.BusMarkupSettings.AsNoTracking().Where(x => x.Status == "Active").ToListAsync(ct);
            return (
                active.FirstOrDefault(x => x.SeatType.Equals("Seater", StringComparison.OrdinalIgnoreCase)),
                active.FirstOrDefault(x => x.SeatType.Equals("Sleeper", StringComparison.OrdinalIgnoreCase))
            );
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? FirstPointId(JsonNode? arrNode)
    {
        if (arrNode is JsonArray arr && arr.Count > 0 && arr[0] != null)
        {
            return arr[0]!["CityPointIndex"]?.ToString()
                ?? arr[0]!["CityPointLocationId"]?.ToString()
                ?? arr[0]!["PointId"]?.ToString()
                ?? arr[0]!["Id"]?.ToString();
        }
        return null;
    }

    private static void ExtractSeatNodes(JsonNode? deckNode, List<JsonNode> target)
    {
        if (deckNode is JsonArray deckArr)
        {
            foreach (var row in deckArr)
            {
                if (row is JsonArray rowArr)
                {
                    foreach (var seat in rowArr) if (seat != null) target.Add(seat);
                }
                else if (row is JsonObject rowObj)
                {
                    foreach (var kv in rowObj) if (kv.Value != null) target.Add(kv.Value);
                }
            }
        }
        else if (deckNode is JsonObject deckObj)
        {
            foreach (var rowProp in deckObj)
            {
                if (rowProp.Value is JsonArray rowArr)
                {
                    foreach (var seat in rowArr) if (seat != null) target.Add(seat);
                }
                else if (rowProp.Value is JsonObject rowObj)
                {
                    foreach (var kv in rowObj) if (kv.Value != null) target.Add(kv.Value);
                }
            }
        }
    }
}
