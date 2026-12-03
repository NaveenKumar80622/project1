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

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;

public class GetFlightFareRulesTool : ITravelAssistantTool
{
    private readonly ISrdvFlightService _flightService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetFlightFareRulesTool> _logger;

    public GetFlightFareRulesTool(
        ISrdvFlightService flightService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetFlightFareRulesTool> logger)
    {
        _flightService = flightService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_flight_fare_rules";
    public string Description => "Retrieve airline fare rules (cancellation fees, date change fees, baggage rules) for a flight from the current session (read-only).";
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

            var rawJson = await _flightService.GetFareRuleRawAsync(new AirFareRuleRequestDto
            {
                TraceId = traceId,
                ResultIndex = storedRef.ResultIndex
            }).WaitAsync(timeoutCts.Token);

            sw.Stop();

            var root = JsonNode.Parse(rawJson);
            var responseObj = root?["Response"] ?? root;
            var errCode = responseObj?["Error"]?["ErrorCode"]?.ToString();
            if (!string.IsNullOrWhiteSpace(errCode) && errCode != "0")
            {
                var errMsg = responseObj?["Error"]?["ErrorMessage"]?.ToString() ?? "Fare rules unavailable.";
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "flight",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = $"Could not fetch fare rules: {errMsg}"
                };
            }

            var rules = new List<string>();
            string? fareBasis = null;
            var resultsNode = responseObj?["Results"] ?? responseObj?["FareRules"];
            if (resultsNode is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item == null) continue;
                    fareBasis ??= item["FareBasisCode"]?.ToString()?.Trim();
                    var detail = TravelAssistantToolHelpers.StripHtml(item["FareRuleDetail"]?.ToString());
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        rules.Add(detail.Length > 1200 ? detail[..1200] + "..." : detail);
                    }
                }
            }

            if (rules.Count == 0)
            {
                rules.Add("Supplier returned no structured fare-rule text; inspect exact penalty slabs on PickNBook checkout before paying.");
            }

            var route = card?.NavigationRoute ?? "/search/flights";
            var dto = new FlightFareRulesCardDto
            {
                ResultRef = storedRef.ResultRef,
                Airline = card?.Airline ?? storedRef.DisplayTitle ?? "Flight",
                FareBasisCode = fareBasis,
                Origin = card?.Origin ?? storedRef.Origin,
                Destination = card?.Destination ?? storedRef.Destination,
                Rules = rules,
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "flight",
                ResultType = "flightFareRules",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = dto,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = "Continue on PickNBook",
                        Route = route,
                        Vertical = "flight",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Get fare quote for {storedRef.ResultRef}",
                    "Compare with cheapest flight",
                    "Continue on PickNBook"
                },
                SummaryForModel = $"Retrieved {rules.Count} fare rule section(s) for {dto.Airline} ({storedRef.ResultRef}).",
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
                Vertical = "flight",
                ErrorCode = "SUPPLIER_TIMEOUT",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Fare rules request timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetFlightFareRules failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Could not fetch airline fare rules from the supplier right now."
            };
        }
    }
}
