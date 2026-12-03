using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;

/// <summary>
/// Deterministically refines/filters the active session's cached supplier results for follow-up turns
/// (e.g., "AC sleeper", "below 1000", "arrive before 7 AM", "non-stop", "4-star", "free cancellation")
/// without losing route, dates, or session context.
/// </summary>
public class FilterStoredResultsTool : ITravelAssistantTool
{
    private readonly TravelAssistantSettings _settings;

    public FilterStoredResultsTool(IOptions<TravelAssistantSettings> settings)
    {
        _settings = settings.Value;
    }

    public string Name => "filter_stored_results";
    public string Description => "Filter and sort the already-fetched bus, flight, or hotel results in the current session by price, AC/sleeper/seater, departure period, arrival time, stops, airline, rating, meal plan, or location.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["vertical"] = new() { Type = Type.String, Description = "bus, flight, or hotel." },
            ["maxPrice"] = new() { Type = Type.Number, Description = "Maximum fare/price in INR." },
            ["minPrice"] = new() { Type = Type.Number, Description = "Minimum fare/price in INR." },
            ["departurePeriod"] = new() { Type = Type.String, Description = "morning, afternoon, evening, or night." },
            ["arriveBeforeTime"] = new() { Type = Type.String, Description = "Arrival cutoff time like 07:00." },
            ["isAc"] = new() { Type = Type.Boolean, Description = "Bus only: true for AC, false for Non-AC." },
            ["isSleeper"] = new() { Type = Type.Boolean, Description = "Bus only: true for sleeper buses." },
            ["isSeater"] = new() { Type = Type.Boolean, Description = "Bus only: true for seater buses." },
            ["airline"] = new() { Type = Type.String, Description = "Flight only: airline name or IATA code." },
            ["nonStopOnly"] = new() { Type = Type.Boolean, Description = "Flight only: true for direct/non-stop flights." },
            ["minStarRating"] = new() { Type = Type.Number, Description = "Hotel only: minimum star rating." },
            ["freeCancellationOnly"] = new() { Type = Type.Boolean, Description = "Hotel only: true for free cancellation." },
            ["mealPlan"] = new() { Type = Type.String, Description = "Hotel only: meal plan filter." },
            ["locationKeyword"] = new() { Type = Type.String, Description = "Location/area or boarding keyword." },
            ["sortBy"] = new() { Type = Type.String, Description = "price_asc, price_desc, duration_asc, rating_desc, departure_asc." }
        }
    };

    public Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var vertical = TravelAssistantToolHelpers.GetString(arguments, "vertical");
        if (string.IsNullOrWhiteSpace(vertical)) vertical = session.ActiveVertical;
        vertical = vertical?.Trim().ToLowerInvariant() ?? "bus";

        var maxPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "maxPrice");
        var minPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "minPrice");
        var departurePeriod = TravelAssistantToolHelpers.GetString(arguments, "departurePeriod");
        var arriveBefore = TravelAssistantToolHelpers.GetString(arguments, "arriveBeforeTime");
        var isAc = TravelAssistantToolHelpers.GetBool(arguments, "isAc");
        var isSleeper = TravelAssistantToolHelpers.GetBool(arguments, "isSleeper");
        var isSeater = TravelAssistantToolHelpers.GetBool(arguments, "isSeater");
        var airline = TravelAssistantToolHelpers.GetString(arguments, "airline");
        var nonStopOnly = TravelAssistantToolHelpers.GetBool(arguments, "nonStopOnly");
        var minStar = TravelAssistantToolHelpers.GetDouble(arguments, "minStarRating");
        var freeCancel = TravelAssistantToolHelpers.GetBool(arguments, "freeCancellationOnly");
        var mealPlan = TravelAssistantToolHelpers.GetString(arguments, "mealPlan");
        var locKeyword = TravelAssistantToolHelpers.GetString(arguments, "locationKeyword");
        var sortBy = TravelAssistantToolHelpers.GetString(arguments, "sortBy")?.ToLowerInvariant();

        if (maxPrice.HasValue && maxPrice.Value > 0) session.PreferredBudget = maxPrice.Value;
        int limit = Math.Clamp(_settings.MaxSearchResultsReturned, 5, 25);

        if (vertical == "bus")
        {
            var src = session.TravelContext.LastBusResults;
            if (src.Count == 0) return Task.FromResult(EmptyPool("bus"));

            var q = src.Where(b =>
            {
                if (maxPrice.HasValue && b.Fare > maxPrice.Value) return false;
                if (minPrice.HasValue && b.Fare < minPrice.Value) return false;
                if (isAc.HasValue && b.IsAc != isAc.Value) return false;
                if (isSleeper == true && b.IsSleeper != true) return false;
                if (isSeater == true && b.IsSeater != true) return false;
                if (!TravelAssistantToolHelpers.MatchesDeparturePeriod(b.DepartureTime, departurePeriod)) return false;
                if (!TravelAssistantToolHelpers.MatchesArriveBefore(b.ArrivalTime, arriveBefore)) return false;
                if (!string.IsNullOrWhiteSpace(locKeyword) &&
                    !b.BoardingPointsPreview.Any(p => p.Contains(locKeyword, StringComparison.OrdinalIgnoreCase)) &&
                    !b.OperatorName.Contains(locKeyword, StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            });

            q = sortBy switch
            {
                "price_desc" => q.OrderByDescending(b => b.Fare),
                "duration_asc" => q.OrderBy(b => b.DurationMinutes ?? int.MaxValue).ThenBy(b => b.Fare),
                "departure_asc" => q.OrderBy(b => b.DepartureTime),
                _ => q.OrderBy(b => b.Fare)
            };

            var list = q.Take(limit).ToList();
            return Task.FromResult(new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "bus",
                ResultType = "busSearchResults",
                Data = list,
                Actions = list.Count > 0
                    ? new() { new TravelAssistantActionDto { Type = "navigate", Label = "View Buses on PickNBook", Route = list[0].NavigationRoute, Vertical = "bus" } }
                    : new(),
                QuickReplies = list.Count > 0
                    ? new() { "Show cheapest bus", $"Show boarding points for {list[0].ResultRef}", "Continue on PickNBook" }
                    : new() { "Increase budget", "Show all bus types" },
                SummaryForModel = list.Count > 0
                    ? $"Filtered to {list.Count} bus option(s) matching your criteria."
                    : "No buses in the current search matched those filters.",
                StructuredPayloadForModel = list
            });
        }

        if (vertical == "flight")
        {
            var src = session.TravelContext.LastFlightResults;
            if (src.Count == 0) return Task.FromResult(EmptyPool("flight"));

            var q = src.Where(f =>
            {
                if (maxPrice.HasValue && f.Fare > maxPrice.Value) return false;
                if (minPrice.HasValue && f.Fare < minPrice.Value) return false;
                if (nonStopOnly == true && f.Stops > 0) return false;
                if (!string.IsNullOrWhiteSpace(airline) &&
                    !f.Airline.Contains(airline, StringComparison.OrdinalIgnoreCase) &&
                    !(f.AirlineCode?.Equals(airline, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
                if (!TravelAssistantToolHelpers.MatchesDeparturePeriod(f.DepartureTime, departurePeriod)) return false;
                if (!TravelAssistantToolHelpers.MatchesArriveBefore(f.ArrivalTime, arriveBefore)) return false;
                return true;
            });

            q = sortBy switch
            {
                "price_desc" => q.OrderByDescending(f => f.Fare),
                "duration_asc" => q.OrderBy(f => f.DurationMinutes > 0 ? f.DurationMinutes : int.MaxValue).ThenBy(f => f.Fare),
                "departure_asc" => q.OrderBy(f => f.DepartureTime),
                _ => q.OrderBy(f => f.Fare)
            };

            var list = q.Take(limit).ToList();
            return Task.FromResult(new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "flight",
                ResultType = "flightSearchResults",
                Data = list,
                Actions = list.Count > 0
                    ? new() { new TravelAssistantActionDto { Type = "navigate", Label = "View Flights on PickNBook", Route = list[0].NavigationRoute, Vertical = "flight" } }
                    : new(),
                QuickReplies = list.Count > 0
                    ? new() { "Shortest duration flight", $"Get fare quote for {list[0].ResultRef}", "Continue on PickNBook" }
                    : new() { "Include 1-stop flights", "Increase budget" },
                SummaryForModel = list.Count > 0
                    ? $"Filtered to {list.Count} flight option(s) matching your criteria."
                    : "No flights in the current search matched those filters.",
                StructuredPayloadForModel = list
            });
        }

        if (vertical == "hotel")
        {
            var src = session.TravelContext.LastHotelResults;
            if (src.Count == 0) return Task.FromResult(EmptyPool("hotel"));

            var q = src.Where(h =>
            {
                if (maxPrice.HasValue && (h.PricePerNight ?? h.Price) > maxPrice.Value && h.Price > maxPrice.Value) return false;
                if (minPrice.HasValue && h.Price < minPrice.Value) return false;
                if (minStar.HasValue && (h.StarRating ?? 0) < minStar.Value) return false;
                if (freeCancel == true && h.FreeCancellation != true) return false;
                if (!string.IsNullOrWhiteSpace(mealPlan) &&
                    !(h.MealPlan?.Contains(mealPlan, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
                if (!string.IsNullOrWhiteSpace(locKeyword) &&
                    !h.Location.Contains(locKeyword, StringComparison.OrdinalIgnoreCase) &&
                    !h.HotelName.Contains(locKeyword, StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            });

            q = sortBy switch
            {
                "price_desc" => q.OrderByDescending(h => h.Price),
                "rating_desc" => q.OrderByDescending(h => h.StarRating ?? 0).ThenBy(h => h.Price),
                _ => q.OrderBy(h => h.Price)
            };

            var list = q.Take(limit).ToList();
            return Task.FromResult(new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "hotel",
                ResultType = "hotelSearchResults",
                Data = list,
                Actions = list.Count > 0
                    ? new() { new TravelAssistantActionDto { Type = "navigate", Label = "View Hotels on PickNBook", Route = list[0].NavigationRoute, Vertical = "hotel" } }
                    : new(),
                QuickReplies = list.Count > 0
                    ? new() { "Compare top hotels", $"Show rooms for {list[0].ResultRef}", "Continue on PickNBook" }
                    : new() { "Show all hotels", "Increase budget" },
                SummaryForModel = list.Count > 0
                    ? $"Filtered to {list.Count} hotel option(s) matching your criteria."
                    : "No hotels in the current search matched those filters.",
                StructuredPayloadForModel = list
            });
        }

        return Task.FromResult(EmptyPool(vertical));
    }

    private TravelAssistantToolExecutionResult EmptyPool(string vertical) => new()
    {
        Success = false,
        ToolName = Name,
        Vertical = vertical,
        ErrorCode = "NO_STORED_RESULTS",
        SummaryForModel = $"There are no stored {vertical} results in this session yet. Please perform a search first."
    };
}
