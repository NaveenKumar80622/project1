using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;

/// <summary>
/// Performs deterministic numerical comparison on stored live supplier results in the session.
/// </summary>
public class CompareTravelOptionsTool : ITravelAssistantTool
{
    public string Name => "compare_travel_options";
    public string Description => "Compare stored bus, flight, or hotel options numerically by price, duration, stops, rating, or departure/arrival time using verified session results.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["vertical"] = new() { Type = Type.String, Description = "bus, flight, or hotel. Defaults to active session vertical." },
            ["resultRefs"] = new()
            {
                Type = Type.Array,
                Items = new Schema { Type = Type.String },
                Description = "Optional specific references to compare, e.g. ['flt_2', 'flt_3']."
            },
            ["metric"] = new() { Type = Type.String, Description = "Comparison focus: price, duration, rating, departure, arrival, or overall." }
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

        var metric = TravelAssistantToolHelpers.GetString(arguments, "metric");
        if (string.IsNullOrWhiteSpace(metric)) metric = "overall";
        metric = metric.Trim().ToLowerInvariant();

        var requestedRefs = TravelAssistantToolHelpers.GetStringArray(arguments, "resultRefs");

        if (vertical == "bus")
        {
            var pool = ResolvePool(session.TravelContext.LastBusResults, requestedRefs, b => b.ResultRef, session);
            if (pool.Count == 0) return Task.FromResult(NoResults("bus"));

            var sorted = metric switch
            {
                "duration" or "fastest" or "shortest" => pool.OrderBy(b => b.DurationMinutes ?? int.MaxValue).ThenBy(b => b.Fare).ToList(),
                "departure" or "earliest" => pool.OrderBy(b => b.DepartureTime).ThenBy(b => b.Fare).ToList(),
                "arrival" => pool.OrderBy(b => b.ArrivalTime).ThenBy(b => b.Fare).ToList(),
                _ => pool.OrderBy(b => b.Fare).ThenBy(b => b.DurationMinutes ?? int.MaxValue).ToList()
            };

            var best = sorted[0];
            session.SelectedResultRef = best.ResultRef;
            var items = sorted.Take(5).Select(b => new TravelComparisonItemDto
            {
                ResultRef = b.ResultRef,
                Title = b.OperatorName,
                Subtitle = b.BusType,
                Price = b.Fare,
                DepartureTime = b.DepartureTime,
                ArrivalTime = b.ArrivalTime,
                Duration = b.Duration,
                DurationMinutes = b.DurationMinutes,
                AvailableSeats = b.AvailableSeats,
                Highlights = $"{(b.IsAc == true ? "AC" : "Non-AC")} | {(b.IsSleeper == true ? "Sleeper" : "Seater")}",
                NavigationRoute = b.NavigationRoute
            }).ToList();

            var cheapest = pool.OrderBy(b => b.Fare).First();
            var dto = new TravelComparisonDto
            {
                Vertical = "bus",
                Metric = metric,
                RecommendedResultRef = best.ResultRef,
                RecommendedReason = metric is "duration" or "fastest" or "shortest"
                    ? $"{best.OperatorName} has the shortest journey time ({best.Duration ?? "N/A"}) at INR {best.Fare}."
                    : $"{cheapest.OperatorName} is the lowest-priced option at INR {cheapest.Fare} ({cheapest.BusType}).",
                Summary = $"Compared {items.Count} bus options on {metric}. Lowest fare: INR {cheapest.Fare} ({cheapest.OperatorName}).",
                Items = items
            };

            return Task.FromResult(SuccessResult("bus", dto, best.NavigationRoute, best.ResultRef));
        }

        if (vertical == "flight")
        {
            var pool = ResolvePool(session.TravelContext.LastFlightResults, requestedRefs, f => f.ResultRef, session);
            if (pool.Count == 0) return Task.FromResult(NoResults("flight"));

            var sorted = metric switch
            {
                "duration" or "fastest" or "shortest" => pool.OrderBy(f => f.DurationMinutes > 0 ? f.DurationMinutes : int.MaxValue).ThenBy(f => f.Fare).ToList(),
                "stops" or "nonstop" => pool.OrderBy(f => f.Stops).ThenBy(f => f.Fare).ToList(),
                "departure" => pool.OrderBy(f => f.DepartureTime).ThenBy(f => f.Fare).ToList(),
                _ => pool.OrderBy(f => f.Fare).ThenBy(f => f.DurationMinutes).ToList()
            };

            var best = sorted[0];
            session.SelectedResultRef = best.ResultRef;
            var shortest = pool.Where(f => f.DurationMinutes > 0).OrderBy(f => f.DurationMinutes).FirstOrDefault() ?? best;
            var cheapest = pool.OrderBy(f => f.Fare).First();

            var items = sorted.Take(5).Select(f => new TravelComparisonItemDto
            {
                ResultRef = f.ResultRef,
                Title = f.Airline,
                Subtitle = f.FlightNumber ?? $"{f.Origin} → {f.Destination}",
                Price = f.Fare,
                DepartureTime = f.DepartureTime,
                ArrivalTime = f.ArrivalTime,
                Duration = f.Duration,
                DurationMinutes = f.DurationMinutes,
                Stops = f.Stops,
                AvailableSeats = f.AvailableSeats,
                Highlights = $"{(f.Stops == 0 ? "Non-stop" : $"{f.Stops} stop(s)")}{(f.IsRefundable == true ? " · Refundable" : "")}",
                NavigationRoute = f.NavigationRoute
            }).ToList();

            var dto = new TravelComparisonDto
            {
                Vertical = "flight",
                Metric = metric,
                RecommendedResultRef = best.ResultRef,
                RecommendedReason = metric is "duration" or "fastest" or "shortest"
                    ? $"{shortest.Airline} ({shortest.FlightNumber}) has the shortest duration at {shortest.Duration} for INR {shortest.Fare}."
                    : $"{cheapest.Airline} ({cheapest.FlightNumber}) is cheapest at INR {cheapest.Fare} ({cheapest.Duration}).",
                Summary = $"Compared {items.Count} flights. Cheapest: INR {cheapest.Fare}; Shortest duration: {shortest.Duration} ({shortest.Airline}).",
                Items = items
            };

            return Task.FromResult(SuccessResult("flight", dto, best.NavigationRoute, best.ResultRef));
        }

        if (vertical == "hotel")
        {
            var pool = ResolvePool(session.TravelContext.LastHotelResults, requestedRefs, h => h.ResultRef, session);
            if (pool.Count == 0) return Task.FromResult(NoResults("hotel"));

            var sorted = metric switch
            {
                "rating" => pool.OrderByDescending(h => h.StarRating ?? 0).ThenBy(h => h.Price).ToList(),
                _ => pool.OrderBy(h => h.Price).ThenByDescending(h => h.StarRating ?? 0).ToList()
            };

            var best = sorted[0];
            session.SelectedResultRef = best.ResultRef;
            var cheapest = pool.OrderBy(h => h.Price).First();
            var topRated = pool.OrderByDescending(h => h.StarRating ?? 0).ThenBy(h => h.Price).First();

            var items = sorted.Take(5).Select(h => new TravelComparisonItemDto
            {
                ResultRef = h.ResultRef,
                Title = h.HotelName,
                Subtitle = h.Location,
                Price = h.Price,
                Rating = h.StarRating,
                FreeCancellation = h.FreeCancellation,
                Highlights = $"{(h.StarRating.HasValue ? $"{h.StarRating}-star" : "Hotel")}{(h.FreeCancellation == true ? " · Free cancellation" : "")}",
                NavigationRoute = h.NavigationRoute
            }).ToList();

            var dto = new TravelComparisonDto
            {
                Vertical = "hotel",
                Metric = metric,
                RecommendedResultRef = best.ResultRef,
                RecommendedReason = metric == "rating"
                    ? $"{topRated.HotelName} is highest rated ({topRated.StarRating}-star) at INR {topRated.Price}."
                    : $"{cheapest.HotelName} offers the lowest price at INR {cheapest.Price} ({cheapest.StarRating}-star).",
                Summary = $"Compared {items.Count} hotels. Lowest price: INR {cheapest.Price} ({cheapest.HotelName}); Top rated: {topRated.HotelName} ({topRated.StarRating}-star).",
                Items = items
            };

            return Task.FromResult(SuccessResult("hotel", dto, best.NavigationRoute, best.ResultRef));
        }

        return Task.FromResult(NoResults(vertical));
    }

    private static List<T> ResolvePool<T>(List<T> source, List<string> requestedRefs, Func<T, string> getRef, TravelAssistantSessionDto session)
    {
        if (source.Count == 0) return new List<T>();
        if (requestedRefs == null || requestedRefs.Count == 0) return source;

        var matched = new List<T>();
        foreach (var raw in requestedRefs)
        {
            var resolved = TravelAssistantToolHelpers.ResolveResultReference(session, raw);
            var targetId = resolved?.ResultRef ?? raw;
            var found = source.FirstOrDefault(item => string.Equals(getRef(item), targetId, StringComparison.OrdinalIgnoreCase));
            if (found != null && !matched.Contains(found)) matched.Add(found);
        }
        return matched.Count > 0 ? matched : source;
    }

    private TravelAssistantToolExecutionResult SuccessResult(string vertical, TravelComparisonDto dto, string navRoute, string bestRef) => new()
    {
        Success = true,
        ToolName = Name,
        Vertical = vertical,
        ResultType = "comparison",
        Data = dto,
        Actions = new()
        {
            new TravelAssistantActionDto
            {
                Type = "navigate",
                Label = "Continue on PickNBook",
                Route = navRoute,
                Vertical = vertical,
                ResultRef = bestRef
            }
        },
        QuickReplies = vertical switch
        {
            "bus" => new() { $"Show boarding points for {bestRef}", $"Show seat layout for {bestRef}", "Continue on PickNBook" },
            "flight" => new() { $"Check fare quote for {bestRef}", $"View fare rules for {bestRef}", "Continue on PickNBook" },
            _ => new() { $"Show rooms for {bestRef}", $"Show hotel info for {bestRef}", "Continue on PickNBook" }
        },
        SummaryForModel = dto.Summary + " " + dto.RecommendedReason,
        StructuredPayloadForModel = dto
    };

    private TravelAssistantToolExecutionResult NoResults(string vertical) => new()
    {
        Success = false,
        ToolName = Name,
        Vertical = vertical,
        ErrorCode = "NO_STORED_RESULTS",
        SummaryForModel = $"No {vertical} results are available in this session yet to compare. Please run a search first."
    };
}
