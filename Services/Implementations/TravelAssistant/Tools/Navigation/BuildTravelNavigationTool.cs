using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Navigation;

/// <summary>
/// Builds validated, allowlisted internal PickNBook handoff URLs using opaque selection references
/// and sanitized search parameters. Never creates external redirects or exposes supplier tokens.
/// </summary>
public class BuildTravelNavigationTool : ITravelAssistantTool
{
    private readonly ITravelAssistantKnowledgeProvider _knowledge;

    public BuildTravelNavigationTool(ITravelAssistantKnowledgeProvider knowledge)
    {
        _knowledge = knowledge;
    }

    public string Name => "build_travel_navigation";
    public string Description => "Generate a validated PickNBook page link so the customer can continue to PickNBook's official search or booking page with their travel criteria.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["vertical"] = new() { Type = Type.String, Description = "Target page vertical: bus, flight, hotel, print_ticket, fetch_ticket, web_checkin, refund_policy, support, or my_bookings." },
            ["resultRef"] = new() { Type = Type.String, Description = "Optional opaque result reference like bus_1, flt_2, htl_1." },
            ["origin"] = new() { Type = Type.String, Description = "Optional origin city or IATA code." },
            ["destination"] = new() { Type = Type.String, Description = "Optional destination city or IATA code." },
            ["travelDate"] = new() { Type = Type.String, Description = "Optional departure or check-in date (YYYY-MM-DD)." },
            ["returnDate"] = new() { Type = Type.String, Description = "Optional return or check-out date (YYYY-MM-DD)." }
        }
    };

    public Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var vertical = TravelAssistantToolHelpers.GetString(arguments, "vertical");
        var rawRef = TravelAssistantToolHelpers.GetString(arguments, "resultRef");
        var origin = TravelAssistantToolHelpers.GetString(arguments, "origin");
        var dest = TravelAssistantToolHelpers.GetString(arguments, "destination");
        var travelDate = TravelAssistantToolHelpers.GetString(arguments, "travelDate");
        var returnDate = TravelAssistantToolHelpers.GetString(arguments, "returnDate");

        if (string.IsNullOrWhiteSpace(vertical)) vertical = session.ActiveVertical;
        vertical = (vertical ?? "general").Trim().ToLowerInvariant();

        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, vertical is "bus" or "flight" or "hotel" ? vertical : null);
        if (storedRef != null)
        {
            session.SelectedResultRef = storedRef.ResultRef;
            vertical = storedRef.Vertical;
        }

        origin = string.IsNullOrWhiteSpace(origin) ? (storedRef?.Origin ?? session.Origin) : origin;
        dest = string.IsNullOrWhiteSpace(dest) ? (storedRef?.Destination ?? session.Destination) : dest;
        travelDate = string.IsNullOrWhiteSpace(travelDate) ? (storedRef?.TravelDate ?? session.TravelDate) : travelDate;
        returnDate = string.IsNullOrWhiteSpace(returnDate) ? (storedRef?.ReturnDate ?? session.ReturnDate) : returnDate;

        var (route, label, type) = BuildCandidateRoute(vertical, storedRef, origin, dest, travelDate, returnDate, session);

        var safeRoute = _knowledge.SanitizeInternalPath(route) ?? "/";
        var action = new TravelAssistantActionDto
        {
            Type = type,
            Label = label,
            Route = safeRoute,
            Vertical = vertical,
            ResultRef = storedRef?.ResultRef
        };

        return Task.FromResult(new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = vertical,
            ResultType = "navigation",
            Data = new[] { action },
            Actions = new() { action },
            QuickReplies = new() { "Search another route", "View refund policy" },
            SummaryForModel = $"Generated validated PickNBook navigation link: {action.Label} -> {action.Route}.",
            StructuredPayloadForModel = action
        });
    }

    private static (string Route, string Label, string Type) BuildCandidateRoute(
        string vertical,
        StoredSupplierReferenceDto? storedRef,
        string? origin,
        string? dest,
        string? travelDate,
        string? returnDate,
        TravelAssistantSessionDto session)
    {
        switch (vertical)
        {
            case "bus":
            {
                if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(dest))
                    return ("/?tab=buses", "Open Bus Search on PickNBook", "navigate");

                var srcId = storedRef?.OriginId ??
                            (string.Equals(origin, session.Origin, StringComparison.OrdinalIgnoreCase) ? session.TravelContext.LastBusFromCityId : null);
                var dstId = storedRef?.DestinationId ??
                            (string.Equals(dest, session.Destination, StringComparison.OrdinalIgnoreCase) ? session.TravelContext.LastBusToCityId : null);

                var parts = new List<string>
                {
                    $"source={Uri.EscapeDataString(origin)}",
                    $"destination={Uri.EscapeDataString(dest)}"
                };
                if (!string.IsNullOrWhiteSpace(srcId)) parts.Add($"sourceId={Uri.EscapeDataString(srcId)}");
                if (!string.IsNullOrWhiteSpace(dstId)) parts.Add($"destinationId={Uri.EscapeDataString(dstId)}");
                if (!string.IsNullOrWhiteSpace(travelDate)) parts.Add($"departureDate={Uri.EscapeDataString(travelDate)}");
                parts.Add("tripType=oneway");
                if (storedRef != null)
                {
                    if (!string.IsNullOrWhiteSpace(storedRef.ResultRef)) parts.Add($"selectionRef={Uri.EscapeDataString(storedRef.ResultRef)}");
                    var selectBusKey = !string.IsNullOrWhiteSpace(storedRef.ResultIndex) ? storedRef.ResultIndex : storedRef.OperatorName;
                    if (!string.IsNullOrWhiteSpace(selectBusKey)) parts.Add($"selectBus={Uri.EscapeDataString(selectBusKey)}");
                    var opName = storedRef.OperatorName ?? storedRef.DisplayTitle;
                    if (!string.IsNullOrWhiteSpace(opName)) parts.Add($"selectBusName={Uri.EscapeDataString(opName)}");
                    if (!string.IsNullOrWhiteSpace(storedRef.DepartureTime)) parts.Add($"selectBusDep={Uri.EscapeDataString(storedRef.DepartureTime)}");
                }

                var label = storedRef != null && !string.IsNullOrWhiteSpace(storedRef.DisplayTitle)
                    ? $"Continue with {storedRef.DisplayTitle} on PickNBook"
                    : $"View Buses on PickNBook ({origin} → {dest})";

                return ($"/search/buses?{string.Join("&", parts)}", label, "navigate");
            }
            case "flight":
            {
                if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(dest))
                    return ("/?tab=flights", "Open Flight Search on PickNBook", "navigate");

                var isRoundTrip = !string.IsNullOrWhiteSpace(returnDate) || storedRef?.TripType == "twoway";
                var adults = Math.Clamp(storedRef?.Adults ?? session.Adults, 1, 9);
                var children = Math.Clamp(storedRef?.Children ?? session.Children, 0, 8);
                var infants = Math.Clamp(storedRef?.Infants ?? session.Infants, 0, 4);
                var travellers = adults == 1 ? "1 Adult" : $"{adults} Adults";
                if (children > 0) travellers += children == 1 ? ", 1 Child" : $", {children} Children";
                if (infants > 0) travellers += infants == 1 ? ", 1 Infant" : $", {infants} Infants";

                var srcFormatted = FormatFlightLocationParam(origin, out var srcIata);
                var dstFormatted = FormatFlightLocationParam(dest, out var dstIata);

                var parts = new List<string>
                {
                    $"source={Uri.EscapeDataString(srcFormatted)}",
                    $"destination={Uri.EscapeDataString(dstFormatted)}",
                    $"tripType={(isRoundTrip ? "twoway" : "oneway")}",
                    $"travellers={Uri.EscapeDataString(travellers)}",
                    $"cabinClass={Uri.EscapeDataString(storedRef?.CabinClass ?? "All cabins")}"
                };
                if (!string.IsNullOrWhiteSpace(srcIata)) parts.Add($"fromCode={Uri.EscapeDataString(srcIata)}");
                if (!string.IsNullOrWhiteSpace(dstIata)) parts.Add($"toCode={Uri.EscapeDataString(dstIata)}");
                if (!string.IsNullOrWhiteSpace(travelDate)) parts.Add($"departureDate={Uri.EscapeDataString(travelDate)}");
                if (isRoundTrip && !string.IsNullOrWhiteSpace(returnDate)) parts.Add($"returnDate={Uri.EscapeDataString(returnDate)}");
                if (storedRef != null)
                {
                    if (!string.IsNullOrWhiteSpace(storedRef.ResultRef)) parts.Add($"selectionRef={Uri.EscapeDataString(storedRef.ResultRef)}");
                    var selectFltKey = !string.IsNullOrWhiteSpace(storedRef.ResultIndex) ? storedRef.ResultIndex : storedRef.FlightNumber;
                    if (!string.IsNullOrWhiteSpace(selectFltKey)) parts.Add($"selectFlight={Uri.EscapeDataString(selectFltKey)}");
                    if (!string.IsNullOrWhiteSpace(storedRef.FlightNumber)) parts.Add($"selectFlightNo={Uri.EscapeDataString(storedRef.FlightNumber)}");
                    if (!string.IsNullOrWhiteSpace(storedRef.DepartureTime)) parts.Add($"selectFlightDep={Uri.EscapeDataString(storedRef.DepartureTime)}");
                }

                var label = storedRef != null && !string.IsNullOrWhiteSpace(storedRef.DisplayTitle)
                    ? $"Continue with {storedRef.DisplayTitle} on PickNBook"
                    : "Continue to Flight Results";

                return ($"/search/flights?{string.Join("&", parts)}", label, "navigate");
            }
            case "hotel":
            {
                if (string.IsNullOrWhiteSpace(dest))
                    return ("/?tab=hotels", "Open Hotel Search on PickNBook", "navigate");

                var rooms = Math.Clamp(storedRef?.Rooms ?? session.Rooms, 1, 4);
                var adults = Math.Clamp(storedRef?.Adults ?? session.Adults, 1, 9);
                var children = Math.Clamp(storedRef?.Children ?? session.Children, 0, 6);

                var parts = new List<string>
                {
                    $"destination={Uri.EscapeDataString(dest)}",
                    $"rooms={rooms}",
                    $"adults={adults}",
                    $"children={children}"
                };
                var hotelCityId = storedRef?.CityId ?? session.TravelContext.LastHotelCityId;
                if (!string.IsNullOrWhiteSpace(hotelCityId))
                {
                    parts.Add($"cityId={Uri.EscapeDataString(hotelCityId)}");
                    parts.Add($"internalCityId={Uri.EscapeDataString(hotelCityId)}");
                }
                if (!string.IsNullOrWhiteSpace(travelDate)) parts.Add($"checkInDate={Uri.EscapeDataString(travelDate)}");
                if (!string.IsNullOrWhiteSpace(returnDate)) parts.Add($"checkOutDate={Uri.EscapeDataString(returnDate)}");
                if (storedRef != null)
                {
                    if (!string.IsNullOrWhiteSpace(storedRef.ResultRef)) parts.Add($"selectionRef={Uri.EscapeDataString(storedRef.ResultRef)}");
                    var selectHotelKey = !string.IsNullOrWhiteSpace(storedRef.HotelCode) ? storedRef.HotelCode : storedRef.ResultIndex;
                    if (!string.IsNullOrWhiteSpace(selectHotelKey)) parts.Add($"selectHotel={Uri.EscapeDataString(selectHotelKey)}");
                    var hName = storedRef.HotelName ?? storedRef.DisplayTitle;
                    if (!string.IsNullOrWhiteSpace(hName)) parts.Add($"selectHotelName={Uri.EscapeDataString(hName)}");
                }

                var label = storedRef != null && !string.IsNullOrWhiteSpace(storedRef.DisplayTitle)
                    ? $"View {storedRef.DisplayTitle} on PickNBook"
                    : $"View Hotels in {dest} on PickNBook";

                return ($"/search/hotels?{string.Join("&", parts)}", label, "navigate");
            }
            case "print_ticket":
                return ("/print-ticket", "Print / Download Ticket", "navigate");
            case "fetch_ticket":
                return ("/fetch-ticket", "Fetch Ticket", "navigate");
            case "web_checkin":
                return ("/web-checkin", "Airline Web Check-In", "navigate");
            case "refund_policy":
                return ("/legal/refund-cancellation-policy", "View Refund & Cancellation Policy", "navigate");
            case "support":
                return ("/contact-us", "Contact Customer Support", "support");
            case "my_bookings":
                return ("/dashboard", "Go to My Bookings", "navigate");
            case "bus_bookings":
                return ("/dashboard/bus-bookings", "View Bus Bookings", "navigate");
            case "flight_bookings":
                return ("/dashboard/flight-bookings", "View Flight Bookings", "navigate");
            case "hotel_bookings":
                return ("/dashboard/hotel-bookings", "View Hotel Bookings", "navigate");
            case "login":
                return ("/login?returnTo=/ask-ai", "Sign In to PickNBook", "navigate");
            default:
                return ("/", "Go to PickNBook Home", "navigate");
        }
    }

    private static string FormatFlightLocationParam(string raw, out string iataCode)
    {
        iataCode = string.Empty;
        var trimmed = raw.Trim();
        var paren = System.Text.RegularExpressions.Regex.Match(trimmed, @"\(([A-Za-z]{3})\)");
        if (paren.Success)
        {
            iataCode = paren.Groups[1].Value.ToUpperInvariant();
            return trimmed;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[A-Za-z]{3}$"))
        {
            iataCode = trimmed.ToUpperInvariant();
            return iataCode;
        }

        var aliases = new Dictionary<string, (string City, string Code)>(StringComparer.OrdinalIgnoreCase)
        {
            ["hyderabad"] = ("Hyderabad", "HYD"),
            ["delhi"] = ("Delhi", "DEL"),
            ["new delhi"] = ("Delhi", "DEL"),
            ["mumbai"] = ("Mumbai", "BOM"),
            ["bangalore"] = ("Bengaluru", "BLR"),
            ["bengaluru"] = ("Bengaluru", "BLR"),
            ["chennai"] = ("Chennai", "MAA"),
            ["kolkata"] = ("Kolkata", "CCU"),
            ["goa"] = ("Goa", "GOI"),
            ["kochi"] = ("Kochi", "COK"),
            ["pune"] = ("Pune", "PNQ"),
            ["ahmedabad"] = ("Ahmedabad", "AMD"),
            ["jaipur"] = ("Jaipur", "JAI"),
            ["lucknow"] = ("Lucknow", "LKO"),
            ["dubai"] = ("Dubai", "DXB"),
            ["singapore"] = ("Singapore", "SIN"),
            ["bangkok"] = ("Bangkok", "BKK")
        };

        if (aliases.TryGetValue(trimmed, out var hit))
        {
            iataCode = hit.Code;
            return $"{hit.City} ({hit.Code})";
        }
        return trimmed;
    }
}
