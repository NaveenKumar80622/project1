using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.Extensions.AI;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.AI;

/// <summary>
/// Strict allowlisted registry of read-only travel discovery tools.
/// Rejects any non-read-only tool or forbidden booking/payment/cancellation operation.
/// </summary>
public class TravelAssistantFunctionRegistry
{
    public static readonly IReadOnlySet<string> ApprovedToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "search_buses",
        "get_bus_details",
        "get_bus_seat_layout",
        "search_flights",
        "get_flight_fare_quote",
        "get_flight_fare_rules",
        "get_flight_seat_map",
        "search_hotels",
        "get_hotel_info",
        "get_hotel_rooms",
        "recheck_hotel_availability",
        "compare_travel_options",
        "filter_stored_results",
        "search_travel_faq",
        "build_travel_navigation",
        "get_offers_and_coupons",
        "validate_coupon",
        "get_my_bookings",
        "check_refund_status",
        "find_nearby_places",
        "plan_trip_itinerary"
    };

    private static readonly string[] ForbiddenNameFragments =
    {
        "book",
        "block",
        "reserve",
        "ticket",
        "payment",
        "cashfree",
        "cancel",
        "refund",
        "modify",
        "wallet",
        "sql",
        "admin"
    };

    private readonly Dictionary<string, ITravelAssistantTool> _tools;

    public TravelAssistantFunctionRegistry(IEnumerable<ITravelAssistantTool> tools)
    {
        _tools = new Dictionary<string, ITravelAssistantTool>(StringComparer.OrdinalIgnoreCase);

        foreach (var tool in tools ?? Array.Empty<ITravelAssistantTool>())
        {
            if (tool == null || string.IsNullOrWhiteSpace(tool.Name)) continue;

            if (!tool.IsReadOnly)
            {
                throw new InvalidOperationException($"Security policy violation: Tool '{tool.Name}' is not marked read-only.");
            }

            if (IsForbiddenToolName(tool.Name) || !ApprovedToolNames.Contains(tool.Name))
            {
                throw new InvalidOperationException($"Security policy violation: Tool '{tool.Name}' is not in the approved read-only allowlist.");
            }

            _tools[tool.Name] = tool;
        }
    }

    public IReadOnlyCollection<string> RegisteredToolNames => _tools.Keys.ToList();

    public bool TryGetTool(string? toolName, out ITravelAssistantTool? tool)
    {
        tool = null;
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        var clean = toolName.Trim();
        if (IsForbiddenToolName(clean) || !ApprovedToolNames.Contains(clean)) return false;
        return _tools.TryGetValue(clean, out tool);
    }

    public List<FunctionDeclaration> BuildGeminiFunctionDeclarations()
    {
        return _tools.Values.Select(t => new FunctionDeclaration
        {
            Name = t.Name,
            Description = t.Description,
            Parameters = t.ParametersSchema
        }).ToList();
    }

    public IReadOnlyList<AITool> BuildMicrosoftExtensionsAiTools(TravelAssistantSessionDto session)
    {
        return _tools.Values.Select(t => (AITool)AIFunctionFactory.Create(
            async (JsonElement args, CancellationToken ct) =>
                await t.ExecuteAsync(args, session, ct),
            name: t.Name,
            description: t.Description)).ToList();
    }

    public async Task<TravelAssistantToolExecutionResult> ExecuteApprovedToolAsync(
        string toolName,
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetTool(toolName, out var tool) || tool == null)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = toolName,
                ErrorCode = "TOOL_NOT_ALLOWED",
                SummaryForModel = $"Tool '{toolName}' is not an approved read-only function and was blocked."
            };
        }

        return await tool.ExecuteAsync(arguments, session, cancellationToken);
    }

    public static bool IsForbiddenToolName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (ApprovedToolNames.Contains(name.Trim())) return false;
        return ForbiddenNameFragments.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase));
    }
}
