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

/// <summary>
/// Strictly READ-ONLY hotel availability recheck via SRDV RecheckSearch. Does not create holds or block rooms.
/// </summary>
public class RecheckHotelAvailabilityReadOnlyTool : ITravelAssistantTool
{
    private readonly IHotelService _hotelService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<RecheckHotelAvailabilityReadOnlyTool> _logger;

    public RecheckHotelAvailabilityReadOnlyTool(
        IHotelService hotelService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<RecheckHotelAvailabilityReadOnlyTool> logger)
    {
        _hotelService = hotelService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "recheck_hotel_availability";
    public string Description => "Perform a read-only availability recheck for the active hotel search trace in the session without creating any hold or booking.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Optional hotel reference ID from current session." }
        }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var rawRef = TravelAssistantToolHelpers.GetString(arguments, "resultRef");
        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "hotel");

        var traceStr = storedRef?.TraceId ?? session.TravelContext.LastHotelTraceId;
        if (!long.TryParse(traceStr, out var traceId) || traceId <= 0)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "NO_ACTIVE_HOTEL_SEARCH",
                SummaryForModel = "No active hotel search trace exists in this session. Please search hotels first."
            };
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            var resp = await _hotelService.RecheckSearchAsync(traceId).WaitAsync(timeoutCts.Token);
            sw.Stop();

            if (resp.Error != null && resp.Error.ErrorCode != 0)
            {
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "hotel",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = $"Hotel availability recheck failed: {resp.Error.ErrorMessage}"
                };
            }

            var updatedCount = resp.Results?.Count ?? 0;
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "hotel",
                ResultType = "hotelSearchResults",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = session.TravelContext.LastHotelResults.Take(Math.Clamp(_settings.MaxSearchResultsReturned, 5, 25)).ToList(),
                SummaryForModel = $"Hotel availability rechecked (status={resp.ResultStatus}, count={updatedCount}).",
                StructuredPayloadForModel = new { traceId, resp.ResultStatus, count = updatedCount }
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
                SummaryForModel = "Hotel availability recheck timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "RecheckHotelAvailability failed.");
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Hotel availability recheck failed due to a supplier error."
            };
        }
    }
}
