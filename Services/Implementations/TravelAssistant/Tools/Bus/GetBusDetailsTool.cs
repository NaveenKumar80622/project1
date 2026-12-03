using System;
using System.Collections.Generic;
using System.Diagnostics;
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

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;

public class GetBusDetailsTool : ITravelAssistantTool
{
    private readonly ISrdvBusService _busService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetBusDetailsTool> _logger;

    public GetBusDetailsTool(
        ISrdvBusService busService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetBusDetailsTool> logger)
    {
        _busService = busService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_bus_details";
    public string Description => "Retrieve detailed boarding points, dropping points, route timings, and cancellation policy for a bus from the current session search results (read-only).";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Reference ID like bus_1, bus_2, or natural reference like second/cheapest." },
            ["pointKeyword"] = new() { Type = Type.String, Description = "Optional area or boarding/dropping point name to highlight, e.g. Kukatpally." }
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
        var pointKeyword = TravelAssistantToolHelpers.GetString(arguments, "pointKeyword");

        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "bus");
        if (storedRef == null || string.IsNullOrWhiteSpace(storedRef.TraceId) || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "INVALID_RESULT_REF",
                SummaryForModel = "No matching bus search result found in the current session. Please search buses first."
            };
        }

        session.SelectedResultRef = storedRef.ResultRef;
        var card = session.TravelContext.LastBusResults.FirstOrDefault(b => b.ResultRef == storedRef.ResultRef);

        var boardingPoints = storedRef.CachedBoardingPoints ?? new List<BusPointInfoDto>();
        var droppingPoints = storedRef.CachedDroppingPoints ?? new List<BusPointInfoDto>();

        if (boardingPoints.Count == 0 && droppingPoints.Count == 0)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

                var rawJson = await _busService.GetBoardingPointDetailsProxyAsync(new BusBoardingPointsProxyRequestDto
                {
                    TraceId = storedRef.TraceId,
                    SrdvIndex = storedRef.SrdvIndex?.ToString() ?? string.Empty,
                    ResultIndex = storedRef.ResultIndex
                }).WaitAsync(timeoutCts.Token);

                var node = JsonNode.Parse(rawJson);
                boardingPoints = ParsePoints(node?["BoardingPointsDetails"] ?? node?["BoardingPoints"]);
                droppingPoints = ParsePoints(node?["DroppingPointsDetails"] ?? node?["DroppingPoints"]);

                storedRef.CachedBoardingPoints = boardingPoints;
                storedRef.CachedDroppingPoints = droppingPoints;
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
                    SummaryForModel = "Timed out while retrieving boarding and dropping points."
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogWarning(ex, "GetBoardingPointDetails failed for {ResultRef}.", storedRef.ResultRef);
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "bus",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = "Could not fetch boarding points from the bus supplier right now."
                };
            }
        }

        sw.Stop();

        var filteredBoarding = string.IsNullOrWhiteSpace(pointKeyword)
            ? boardingPoints
            : boardingPoints.Where(p =>
                p.Name.Contains(pointKeyword, StringComparison.OrdinalIgnoreCase) ||
                (p.Location?.Contains(pointKeyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.Address?.Contains(pointKeyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.Landmark?.Contains(pointKeyword, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        var displayBoarding = filteredBoarding.Count > 0 ? filteredBoarding : boardingPoints;

        var route = card?.NavigationRoute
            ?? $"/search/buses?source={Uri.EscapeDataString(storedRef.Origin ?? "")}&sourceId={storedRef.OriginId}&destination={Uri.EscapeDataString(storedRef.Destination ?? "")}&destinationId={storedRef.DestinationId}&departureDate={storedRef.TravelDate}&tripType=oneway&selectionRef={Uri.EscapeDataString(storedRef.ResultRef)}";

        var detailsDto = new BusDetailsCardDto
        {
            ResultRef = storedRef.ResultRef,
            OperatorName = card?.OperatorName ?? storedRef.DisplayTitle ?? "Bus",
            BusType = card?.BusType ?? string.Empty,
            Origin = card?.Origin ?? storedRef.Origin ?? string.Empty,
            Destination = card?.Destination ?? storedRef.Destination ?? string.Empty,
            TravelDate = card?.TravelDate ?? storedRef.TravelDate ?? string.Empty,
            DepartureTime = card?.DepartureTime ?? string.Empty,
            ArrivalTime = card?.ArrivalTime ?? string.Empty,
            Fare = card?.Fare ?? storedRef.Fare,
            AvailableSeats = card?.AvailableSeats,
            BpDpSeatLayoutRequired = storedRef.BpDpSeatLayout,
            CancellationSummary = card?.CancellationSummary,
            BoardingPoints = displayBoarding,
            DroppingPoints = droppingPoints,
            NavigationRoute = route
        };

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = "bus",
            ResultType = "busDetails",
            SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
            Data = detailsDto,
            Actions = new()
            {
                new TravelAssistantActionDto
                {
                    Type = "navigate",
                    Label = $"Continue with {detailsDto.OperatorName} on PickNBook",
                    Route = route,
                    Vertical = "bus",
                    ResultRef = storedRef.ResultRef
                }
            },
            QuickReplies = new()
            {
                $"Show seat layout for {storedRef.ResultRef}",
                "Compare with cheapest bus",
                "Continue on PickNBook"
            },
            SummaryForModel = $"Retrieved {displayBoarding.Count} boarding point(s) and {droppingPoints.Count} dropping point(s) for {detailsDto.OperatorName} ({storedRef.ResultRef}).",
            StructuredPayloadForModel = detailsDto
        };
    }

    private static List<BusPointInfoDto> ParsePoints(JsonNode? arrNode)
    {
        var points = new List<BusPointInfoDto>();
        if (arrNode is not JsonArray arr) return points;

        foreach (var item in arr)
        {
            if (item == null) continue;
            var id = item["CityPointIndex"]?.ToString()
                  ?? item["CityPointLocationId"]?.ToString()
                  ?? item["PointId"]?.ToString()
                  ?? item["Id"]?.ToString()
                  ?? string.Empty;

            var name = item["CityPointName"]?.ToString()
                    ?? item["Name"]?.ToString()
                    ?? item["CityPointLocation"]?.ToString()
                    ?? string.Empty;

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id)) continue;

            points.Add(new BusPointInfoDto
            {
                PointId = id.Trim(),
                Name = name.Trim(),
                Location = item["CityPointLocation"]?.ToString()?.Trim(),
                Address = item["CityPointAddress"]?.ToString()?.Trim() ?? item["Address"]?.ToString()?.Trim(),
                Landmark = item["CityPointLandmark"]?.ToString()?.Trim() ?? item["Landmark"]?.ToString()?.Trim(),
                Time = item["CityPointTime"]?.ToString()?.Trim() ?? item["Time"]?.ToString()?.Trim(),
                ContactNumber = item["CityPointContactNumber"]?.ToString()?.Trim() ?? item["ContactNumber"]?.ToString()?.Trim()
            });
        }

        return points;
    }
}
