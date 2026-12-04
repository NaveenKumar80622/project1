using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
using PickNBook.Api.Services.Interfaces;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;

public class SearchFlightsTool : ITravelAssistantTool
{
    private static readonly Dictionary<string, (string City, string Code)> CommonAirportAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["hyderabad"] = ("Hyderabad", "HYD"),
            ["hyd"] = ("Hyderabad", "HYD"),
            ["delhi"] = ("Delhi", "DEL"),
            ["new delhi"] = ("Delhi", "DEL"),
            ["del"] = ("Delhi", "DEL"),
            ["mumbai"] = ("Mumbai", "BOM"),
            ["bombay"] = ("Mumbai", "BOM"),
            ["bom"] = ("Mumbai", "BOM"),
            ["bangalore"] = ("Bengaluru", "BLR"),
            ["bengaluru"] = ("Bengaluru", "BLR"),
            ["blr"] = ("Bengaluru", "BLR"),
            ["chennai"] = ("Chennai", "MAA"),
            ["madras"] = ("Chennai", "MAA"),
            ["maa"] = ("Chennai", "MAA"),
            ["kolkata"] = ("Kolkata", "CCU"),
            ["calcutta"] = ("Kolkata", "CCU"),
            ["ccu"] = ("Kolkata", "CCU"),
            ["goa"] = ("Goa", "GOI"),
            ["goi"] = ("Goa", "GOI"),
            ["gox"] = ("Goa (Mopa)", "GOX"),
            ["kochi"] = ("Kochi", "COK"),
            ["cochin"] = ("Kochi", "COK"),
            ["cok"] = ("Kochi", "COK"),
            ["pune"] = ("Pune", "PNQ"),
            ["pnq"] = ("Pune", "PNQ"),
            ["ahmedabad"] = ("Ahmedabad", "AMD"),
            ["amd"] = ("Ahmedabad", "AMD"),
            ["jaipur"] = ("Jaipur", "JAI"),
            ["jai"] = ("Jaipur", "JAI"),
            ["lucknow"] = ("Lucknow", "LKO"),
            ["lko"] = ("Lucknow", "LKO"),
            ["dubai"] = ("Dubai", "DXB"),
            ["dxb"] = ("Dubai", "DXB"),
            ["singapore"] = ("Singapore", "SIN"),
            ["sin"] = ("Singapore", "SIN"),
            ["bangkok"] = ("Bangkok", "BKK"),
            ["bkk"] = ("Bangkok", "BKK")
        };

    private readonly ISrdvFlightService _flightService;
    private readonly IPlacesService _placesService;
    private readonly IAirlineLookupService _airlineLookup;
    private readonly IFlightPricingService _pricingService;
    private readonly AppDbContext _dbContext;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<SearchFlightsTool> _logger;

    public SearchFlightsTool(
        ISrdvFlightService flightService,
        IPlacesService placesService,
        IAirlineLookupService airlineLookup,
        IFlightPricingService pricingService,
        AppDbContext dbContext,
        IOptions<TravelAssistantSettings> settings,
        ILogger<SearchFlightsTool> logger)
    {
        _flightService = flightService;
        _placesService = placesService;
        _airlineLookup = airlineLookup;
        _pricingService = pricingService;
        _dbContext = dbContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "search_flights";
    public string Description => "Search live flights between origin and destination cities or IATA codes using PickNBook's SRDV Flight V8 integration (read-only).";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["origin"] = new() { Type = Type.String, Description = "Origin city or 3-letter IATA airport code, e.g. Hyderabad or HYD." },
            ["destination"] = new() { Type = Type.String, Description = "Destination city or 3-letter IATA airport code, e.g. Delhi or DEL." },
            ["departureDate"] = new() { Type = Type.String, Description = "Departure date in YYYY-MM-DD format (or today/tomorrow)." },
            ["returnDate"] = new() { Type = Type.String, Description = "Optional return date in YYYY-MM-DD for round-trip flights." },
            ["tripType"] = new() { Type = Type.String, Description = "oneWay or roundTrip." },
            ["adults"] = new() { Type = Type.Integer, Description = "Number of adult passengers (1-9)." },
            ["children"] = new() { Type = Type.Integer, Description = "Number of child passengers (0-8)." },
            ["infants"] = new() { Type = Type.Integer, Description = "Number of infant passengers (0-9)." },
            ["cabinClass"] = new() { Type = Type.String, Description = "Cabin class: all, economy, premiumEconomy, business, or first." },
            ["nonStopOnly"] = new() { Type = Type.Boolean, Description = "Optional filter for direct/non-stop flights only." },
            ["maxPrice"] = new() { Type = Type.Number, Description = "Optional maximum total fare in INR." },
            ["airline"] = new() { Type = Type.String, Description = "Optional airline name or code filter." },
            ["departurePeriod"] = new() { Type = Type.String, Description = "Optional departure window: morning, afternoon, evening, or night." }
        },
        Required = new List<string> { "origin", "destination" }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var todayIst = TravelAssistantToolHelpers.TodayIst();

        var originRaw = TravelAssistantToolHelpers.GetString(arguments, "origin");
        if (string.IsNullOrWhiteSpace(originRaw)) originRaw = session.Origin ?? string.Empty;

        var destRaw = TravelAssistantToolHelpers.GetString(arguments, "destination");
        if (string.IsNullOrWhiteSpace(destRaw)) destRaw = session.Destination ?? string.Empty;

        var depRaw = TravelAssistantToolHelpers.GetString(arguments, "departureDate");
        if (string.IsNullOrWhiteSpace(depRaw)) depRaw = session.TravelDate ?? string.Empty;

        var retRaw = TravelAssistantToolHelpers.GetString(arguments, "returnDate");
        var tripTypeRaw = TravelAssistantToolHelpers.GetString(arguments, "tripType");

        if (string.IsNullOrWhiteSpace(originRaw) || string.IsNullOrWhiteSpace(destRaw))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "MISSING_LOCATIONS",
                SummaryForModel = "Both origin and destination airport/city are required to search flights."
            };
        }

        if (!TravelAssistantToolHelpers.TryResolveTravelDate(depRaw, todayIst, out var depDate, out var dateErr))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "INVALID_DATE",
                SummaryForModel = dateErr
            };
        }

        var (origCity, origCode) = await ResolveAirportAsync(originRaw, cancellationToken);
        var (destCity, destCode) = await ResolveAirportAsync(destRaw, cancellationToken);

        if (string.IsNullOrWhiteSpace(origCode) || string.IsNullOrWhiteSpace(destCode))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "INVALID_AIRPORT",
                SummaryForModel = string.IsNullOrWhiteSpace(origCode)
                    ? $"Could not resolve an airport code for '{originRaw}'."
                    : $"Could not resolve an airport code for '{destRaw}'."
            };
        }

        if (string.Equals(origCode, destCode, StringComparison.OrdinalIgnoreCase))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SAME_ORIGIN_DESTINATION",
                SummaryForModel = "Origin and destination airports cannot be the same."
            };
        }

        int adults = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "adults") ?? (session.Adults > 0 ? session.Adults : 1), 1, 9);
        int children = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "children") ?? session.Children, 0, 8);
        int infants = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "infants") ?? session.Infants, 0, 9);
        if (infants > adults) infants = adults;

        bool isRoundTrip = !string.IsNullOrWhiteSpace(retRaw) ||
                           tripTypeRaw.Equals("roundTrip", StringComparison.OrdinalIgnoreCase) ||
                           tripTypeRaw.Equals("twoway", StringComparison.OrdinalIgnoreCase);

        DateOnly? retDate = null;
        if (isRoundTrip)
        {
            if (!TravelAssistantToolHelpers.TryResolveTravelDate(string.IsNullOrWhiteSpace(retRaw) ? null : retRaw, depDate, out var parsedRet, out var retErr))
            {
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "flight",
                    ErrorCode = "INVALID_RETURN_DATE",
                    SummaryForModel = retErr
                };
            }
            if (parsedRet < depDate) parsedRet = depDate.AddDays(2);
            retDate = parsedRet;
        }

        var cabinInput = TravelAssistantToolHelpers.GetString(arguments, "cabinClass");
        var cabinCode = MapCabinCode(cabinInput);
        var cabinDisplay = MapCabinDisplayName(cabinInput);
        var nonStopOnly = TravelAssistantToolHelpers.GetBool(arguments, "nonStopOnly");
        var maxPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "maxPrice") ?? session.PreferredBudget;
        var airlineFilter = TravelAssistantToolHelpers.GetString(arguments, "airline");
        var departurePeriod = TravelAssistantToolHelpers.GetString(arguments, "departurePeriod");

        var segments = new List<AirSearchSegmentDto>
        {
            new()
            {
                Origin = origCode,
                Destination = destCode,
                FlightCabinClass = cabinCode,
                PreferredDepartureTime = depDate.ToDateTime(TimeOnly.MinValue),
                PreferredArrivalTime = depDate.ToDateTime(TimeOnly.MinValue)
            }
        };

        if (isRoundTrip && retDate.HasValue)
        {
            segments.Add(new AirSearchSegmentDto
            {
                Origin = destCode,
                Destination = origCode,
                FlightCabinClass = cabinCode,
                PreferredDepartureTime = retDate.Value.ToDateTime(TimeOnly.MinValue),
                PreferredArrivalTime = retDate.Value.ToDateTime(TimeOnly.MinValue)
            });
        }

        var airRequest = new AirSearchRequestDto
        {
            EndUserIp = "127.0.0.1",
            AdultCount = adults,
            ChildCount = children,
            InfantCount = infants,
            JourneyType = isRoundTrip ? "2" : "1",
            CurrencyCode = "INR",
            FareType = "1",
            DirectFlight = nonStopOnly,
            Segments = segments
        };

        string rawJson;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            rawJson = await _flightService.SearchFlightsRawAsync(airRequest).WaitAsync(timeoutCts.Token);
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
                SummaryForModel = "Flight search timed out while contacting the supplier."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "TravelAssistant Flight search failed.");
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Flight search failed due to a temporary supplier error."
            };
        }

        sw.Stop();

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "INVALID_SUPPLIER_RESPONSE",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Received an unreadable response from the flight supplier."
            };
        }

        var responseObj = root?["Response"] ?? root;
        var errorCode = responseObj?["Error"]?["ErrorCode"]?.ToString();
        var depIso = depDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var retIso = retDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(errorCode) && errorCode != "0")
        {
            var errMsg = responseObj?["Error"]?["ErrorMessage"]?.ToString() ?? "No flights found.";
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "flight",
                ResultType = "flightSearchResults",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = Array.Empty<FlightSearchCardDto>(),
                Actions = new() { BuildFlightNavAction(origCity, origCode, destCity, destCode, depIso, retIso, isRoundTrip, adults, children, infants, cabinDisplay) },
                SummaryForModel = $"No flights available for {origCode} to {destCode} on {depIso} ({errMsg})."
            };
        }

        var traceId = responseObj?["TraceId"]?.ToString() ?? string.Empty;
        var resultsArr = responseObj?["Results"] as JsonArray;
        var paxCount = adults + children + infants;
        var tripEnum = isRoundTrip ? TripType.RoundTrip : TripType.OneWay;
        var userIdStr = session.UserId?.ToString() ?? string.Empty;

        var parsed = new List<(FlightSearchCardDto Card, StoredSupplierReferenceDto Ref)>();

        if (resultsArr != null && resultsArr.Count > 0)
        {
            var maxLegs = isRoundTrip ? Math.Min(resultsArr.Count, 2) : 1;
            for (int legIdx = 0; legIdx < maxLegs; legIdx++)
            {
                if (resultsArr[legIdx] is not JsonArray legFlights) continue;
                var legPricingType = (isRoundTrip && maxLegs > 1) ? TripType.OneWay : tripEnum;
                var isReturnLeg = legIdx == 1;
                var defaultOrig = isReturnLeg ? destCode : origCode;
                var defaultDest = isReturnLeg ? origCode : destCode;

                foreach (var fNode in legFlights)
                {
                    if (fNode == null) continue;

                    var segs = ExtractSegmentsList(fNode, out var combinedReturnSegs);
                    if (segs == null || segs.Count == 0) continue;

                    var firstSeg = segs[0];
                    var lastSeg = segs[segs.Count - 1];

                    var airlineCode = firstSeg?["Airline"]?["AirlineCode"]?.ToString()?.Trim().ToUpperInvariant() ?? string.Empty;
                    var rawAirlineName = firstSeg?["Airline"]?["AirlineName"]?.ToString()?.Trim() ?? string.Empty;
                    var airlineName = _airlineLookup.GetAirlineName(airlineCode, rawAirlineName);
                    if (string.IsNullOrWhiteSpace(airlineName)) airlineName = airlineCode;

                    var flightNo = firstSeg?["Airline"]?["FlightNumber"]?.ToString()?.Trim();
                    var flightCodeDisplay = !string.IsNullOrWhiteSpace(airlineCode) && !string.IsNullOrWhiteSpace(flightNo)
                        ? (flightNo.StartsWith(airlineCode, StringComparison.OrdinalIgnoreCase) ? flightNo : $"{airlineCode}-{flightNo}")
                        : flightNo;

                    var segOrigin = firstSeg?["Origin"]?["Airport"]?["AirportCode"]?.ToString() ?? defaultOrig;
                    var segDest = lastSeg?["Destination"]?["Airport"]?["AirportCode"]?.ToString() ?? defaultDest;

                    var depTimeStr = (firstSeg?["DepTime"] ?? firstSeg?["Origin"]?["DepTime"])?.ToString() ?? string.Empty;
                    var arrTimeStr = (lastSeg?["ArrTime"] ?? lastSeg?["Destination"]?["ArrTime"])?.ToString() ?? string.Empty;

                    int totalDurationMin = 0;
                    foreach (var s in segs)
                    {
                        if (int.TryParse(s?["Duration"]?.ToString(), out var sd) && sd > 0) totalDurationMin += sd;
                    }
                    if (totalDurationMin <= 0)
                    {
                        totalDurationMin = TravelAssistantToolHelpers.ComputeDurationMinutes(depTimeStr, arrTimeStr) ?? 0;
                    }

                    var fareObj = ExtractPrimaryFareObject(fNode);

                    decimal baseFare = TryParseDecimal(fareObj?["BaseFare"]);
                    decimal tax = TryParseDecimal(fareObj?["Tax"]);
                    decimal supplierTotal = TryParseDecimal(fareObj?["PublishedFare"]);
                    if (supplierTotal <= 0) supplierTotal = TryParseDecimal(fareObj?["OfferedFare"]);
                    if (supplierTotal <= 0) supplierTotal = baseFare + tax;

                    var segCabinCode = firstSeg?["CabinClass"]?.ToString();
                    var markupCabin = MapMarkupCabinClass(segCabinCode, cabinDisplay);
                    decimal finalFare = supplierTotal;
                    var depDt = DateTime.TryParse(depTimeStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dParsed)
                        ? dParsed
                        : (isReturnLeg && retDate.HasValue ? retDate.Value.ToDateTime(TimeOnly.MinValue) : depDate.ToDateTime(TimeOnly.MinValue));

                    try
                    {
                        var pricing = await _pricingService.CalculatePricingAsync(
                            baseFare,
                            tax,
                            airlineCode,
                            airlineName,
                            segOrigin,
                            segDest,
                            depDt,
                            markupCabin,
                            legPricingType,
                            paxCount,
                            null,
                            userIdStr);
                        if (pricing.FinalAmount > 0) finalFare = pricing.FinalAmount;
                    }
                    catch
                    {
                        // Keep supplier total when DB pricing rules are unavailable (e.g. unit test environment)
                    }

                    if (finalFare <= 0) continue;

                    var stops = Math.Max(0, segs.Count - 1);
                    if (combinedReturnSegs != null && combinedReturnSegs.Count > 0)
                    {
                        stops += Math.Max(0, combinedReturnSegs.Count - 1);
                    }
                    int? seats = int.TryParse(firstSeg?["NoOfSeatAvailable"]?.ToString() ?? fNode["AvailableSeats"]?.ToString(), out var sAvail)
                        ? sAvail
                        : null;
                    bool? isRefundable = bool.TryParse(fNode["IsRefundable"]?.ToString(), out var refFlag) ? refFlag : null;
                    bool isLcc = bool.TryParse(fNode["IsLCC"]?.ToString() ?? fNode["IsLcc"]?.ToString(), out var lccFlag) && lccFlag;

                    var baggage = firstSeg?["Baggage"]?.ToString()?.Trim();
                    var cabinBag = firstSeg?["CabinBaggage"]?.ToString()?.Trim();

                    var resultIndex = fNode["ResultIndex"]?.ToString() ?? string.Empty;
                    var srdvIndex = fNode["SrdvIndex"]?.ToString();
                    var srdvType = fNode["SrdvType"]?.ToString();
                    var itemTrace = fNode["TraceId"]?.ToString();
                    if (string.IsNullOrWhiteSpace(itemTrace)) itemTrace = traceId;

                    var displayAirline = isReturnLeg ? $"{airlineName} (Return)" : airlineName;
                    var card = new FlightSearchCardDto
                    {
                        Airline = displayAirline,
                        AirlineCode = airlineCode,
                        FlightNumber = flightCodeDisplay,
                        Origin = segOrigin,
                        Destination = segDest,
                        DepartureTime = depTimeStr,
                        ArrivalTime = arrTimeStr,
                        DurationMinutes = totalDurationMin,
                        Duration = TravelAssistantToolHelpers.FormatDuration(totalDurationMin),
                        Stops = stops,
                        CabinClass = markupCabin,
                        CheckInBaggage = string.IsNullOrWhiteSpace(baggage) ? null : baggage,
                        CabinBaggage = string.IsNullOrWhiteSpace(cabinBag) ? null : cabinBag,
                        Fare = Math.Round(finalFare, 2),
                        Currency = "INR",
                        AvailableSeats = seats,
                        IsRefundable = isRefundable,
                        IsLcc = isLcc
                    };

                    var refDto = new StoredSupplierReferenceDto
                    {
                        Vertical = "flight",
                        TraceId = itemTrace,
                        ResultIndex = resultIndex,
                        SrdvIndex = long.TryParse(srdvIndex, out var sIdxNum) ? sIdxNum : null,
                        SrdvType = string.IsNullOrWhiteSpace(srdvType) ? "MixAPI" : srdvType,
                        Origin = $"{origCity} ({origCode})",
                        Destination = $"{destCity} ({destCode})",
                        TravelDate = depIso,
                        ReturnDate = retIso,
                        Adults = adults,
                        Children = children,
                        Infants = infants,
                        CabinClass = markupCabin,
                        TripType = isRoundTrip ? "twoway" : "oneway",
                        FlightNumber = flightCodeDisplay,
                        DepartureTime = card.DepartureTime,
                        DisplayTitle = $"{displayAirline} {flightCodeDisplay}".Trim(),
                        Fare = card.Fare
                    };

                    parsed.Add((card, refDto));
                }
            }
        }

        // Apply deterministic filtering
        var filtered = parsed.Where(item =>
        {
            var c = item.Card;
            if (nonStopOnly == true && c.Stops > 0) return false;
            if (maxPrice.HasValue && maxPrice.Value > 0 && c.Fare > maxPrice.Value) return false;
            if (!string.IsNullOrWhiteSpace(airlineFilter))
            {
                var af = airlineFilter.Trim();
                if (!c.Airline.Contains(af, StringComparison.OrdinalIgnoreCase) &&
                    !(c.AirlineCode?.Equals(af, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    return false;
                }
            }
            if (!TravelAssistantToolHelpers.MatchesDeparturePeriod(c.DepartureTime, departurePeriod)) return false;
            return true;
        })
        .OrderBy(item => item.Card.Fare)
        .ToList();

        var maxLimit = Math.Clamp(_settings.MaxSearchResultsReturned, 5, 25);
        var finalCards = new List<FlightSearchCardDto>();

        session.TravelContext.LastFlightResults.Clear();
        foreach (var k in session.TravelContext.ResultReferences.Where(kv => kv.Value.Vertical == "flight").Select(kv => kv.Key).ToList())
        {
            session.TravelContext.ResultReferences.Remove(k);
        }

        for (int i = 0; i < Math.Min(filtered.Count, 30); i++)
        {
            var refId = $"flt_{i + 1}";
            var (card, refDto) = filtered[i];
            card.ResultRef = refId;
            card.NavigationRoute = BuildFlightRoute(
                origCity, origCode, destCity, destCode, depIso, retIso, isRoundTrip,
                adults, children, infants, cabinDisplay, refId,
                refDto.ResultIndex, refDto.FlightNumber, refDto.DepartureTime);
            refDto.ResultRef = refId;

            session.TravelContext.ResultReferences[refId] = refDto;
            if (i < maxLimit) finalCards.Add(card);
        }

        session.ActiveVertical = "flight";
        session.Origin = $"{origCity} ({origCode})";
        session.Destination = $"{destCity} ({destCode})";
        session.TravelDate = depIso;
        session.ReturnDate = retIso;
        session.SelectedResultRef = null;
        session.Adults = adults;
        session.Children = children;
        session.Infants = infants;
        if (maxPrice.HasValue && maxPrice.Value > 0) session.PreferredBudget = maxPrice.Value;
        session.PreferredTravelType = cabinDisplay;
        session.TravelContext.LastFlightTraceId = traceId;
        session.TravelContext.LastFlightResults = filtered.Take(30).Select(x => x.Card).ToList();
        session.TravelContext.LastSearchCriteria = new TravelSearchRequestDto
        {
            Vertical = "flight",
            Origin = origCode,
            Destination = destCode,
            TravelDate = depIso,
            ReturnDate = retIso,
            TripType = isRoundTrip ? "roundTrip" : "oneWay",
            Adults = adults,
            Children = children,
            Infants = infants,
            CabinClass = cabinDisplay,
            NonStopOnly = nonStopOnly,
            MaxPrice = maxPrice,
            AirlineFilter = string.IsNullOrWhiteSpace(airlineFilter) ? null : airlineFilter,
            DeparturePeriod = string.IsNullOrWhiteSpace(departurePeriod) ? null : departurePeriod
        };

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = "flight",
            ResultType = "flightSearchResults",
            SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
            Data = finalCards,
            Actions = new() { BuildFlightNavAction(origCity, origCode, destCity, destCode, depIso, retIso, isRoundTrip, adults, children, infants, cabinDisplay) },
            QuickReplies = finalCards.Count > 0
                ? new() { "Shortest duration flight", "Show non-stop flights", "Check fare rules for first" }
                : new() { "Include connecting flights", "Remove max price filter", "Search buses instead" },
            SummaryForModel = finalCards.Count > 0
                ? $"Found {filtered.Count} matching flights from {origCity} ({origCode}) to {destCity} ({destCode}) on {depIso}."
                : $"Found 0 flights matching the criteria from {origCity} ({origCode}) to {destCity} ({destCode}) on {depIso}.",
            StructuredPayloadForModel = new
            {
                origin = $"{origCity} ({origCode})",
                destination = $"{destCity} ({destCode})",
                departureDate = depIso,
                returnDate = retIso,
                totalFound = filtered.Count,
                flights = finalCards.Select(f => new
                {
                    f.ResultRef,
                    f.Airline,
                    f.FlightNumber,
                    f.DepartureTime,
                    f.ArrivalTime,
                    f.Duration,
                    f.DurationMinutes,
                    f.Stops,
                    f.Fare,
                    f.CheckInBaggage,
                    f.IsRefundable
                })
            }
        };
    }

    private async Task<(string City, string Code)> ResolveAirportAsync(string raw, CancellationToken ct)
    {
        var trimmed = raw.Trim();
        var bracketMatch = Regex.Match(trimmed, @"^(.+?)\s*\(([A-Za-z]{3})\)$");
        if (bracketMatch.Success)
        {
            return (TravelAssistantToolHelpers.CleanCityName(bracketMatch.Groups[1].Value), bracketMatch.Groups[2].Value.ToUpperInvariant());
        }

        if (CommonAirportAliases.TryGetValue(trimmed, out var alias))
        {
            return alias;
        }

        if (Regex.IsMatch(trimmed, @"^[A-Za-z]{3}$"))
        {
            var code = trimmed.ToUpperInvariant();
            try
            {
                var dbMatch = await _dbContext.FlightAirports.AsNoTracking().FirstOrDefaultAsync(a => a.AirportCode == code, ct);
                if (dbMatch != null) return (dbMatch.CityName, dbMatch.AirportCode);
            }
            catch { /* DB optional in isolated tests */ }
            return (code, code);
        }

        try
        {
            var places = await _placesService.GetPlacesAsync(trimmed, "flight", "all", null, 5, ct);
            var first = places.FirstOrDefault();
            if (first != null && !string.IsNullOrWhiteSpace(first.AirportCode))
            {
                return (first.CityName, first.AirportCode.ToUpperInvariant());
            }
        }
        catch { /* fallback */ }

        return (trimmed, string.Empty);
    }

    private static string MapCabinCode(string? input) => (input ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "economy" or "2" => "2",
        "premiumeconomy" or "premium economy" or "3" => "3",
        "business" or "4" => "4",
        "premiumbusiness" or "premium business" or "5" => "5",
        "first" or "6" => "6",
        _ => "1"
    };

    private static string MapCabinDisplayName(string? input) => (input ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "economy" or "2" => "Economy",
        "premiumeconomy" or "premium economy" or "3" => "Premium Economy",
        "business" or "4" => "Business",
        "premiumbusiness" or "premium business" or "5" => "Premium Business",
        "first" or "6" => "First",
        _ => "All cabins"
    };

    private static JsonArray? ExtractSegmentsList(JsonNode fNode, out JsonArray? combinedReturnSegs)
    {
        combinedReturnSegs = null;
        if (fNode["Segments"] is JsonArray topSegs && topSegs.Count > 0)
        {
            if (topSegs[0] is JsonArray nested)
            {
                if (topSegs.Count > 1 && topSegs[1] is JsonArray retNested)
                {
                    combinedReturnSegs = retNested;
                }
                return nested;
            }
            if (topSegs[0] is JsonObject)
            {
                // MixAPI 1D Segments array
                return topSegs;
            }
        }

        if (fNode["FareDataMultiple"] is JsonArray fdm && fdm.Count > 0)
        {
            var fdmSegs = fdm[0]?["FareSegments"] ?? fdm[0]?["Segments"];
            if (fdmSegs is JsonArray fArr && fArr.Count > 0)
            {
                if (fArr[0] is JsonArray fNested) return fNested;
                if (fArr[0] is JsonObject) return fArr;
            }
        }

        return null;
    }

    private static JsonNode? ExtractPrimaryFareObject(JsonNode fNode)
    {
        if (fNode["Fare"] is JsonObject rootFare)
        {
            return rootFare;
        }
        if (fNode["FareDataMultiple"] is JsonArray fdm && fdm.Count > 0)
        {
            return fdm[0]?["Fare"] ?? fdm[0];
        }
        return null;
    }

    private static string MapMarkupCabinClass(string? segmentCabinCode, string? cabinDisplay)
    {
        switch ((segmentCabinCode ?? string.Empty).Trim())
        {
            case "2": return "Economy";
            case "3": return "PremiumEconomy";
            case "4": return "Business";
            case "5": return "PremiumBusiness";
            case "6": return "First";
        }
        return (cabinDisplay ?? "Economy").Trim().ToLowerInvariant() switch
        {
            "premium economy" or "premiumeconomy" => "PremiumEconomy",
            "business" => "Business",
            "premium business" or "premiumbusiness" => "PremiumBusiness",
            "first" => "First",
            _ => "Economy"
        };
    }

    private static decimal TryParseDecimal(JsonNode? node)
    {
        if (node == null) return 0m;
        return decimal.TryParse(node.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    }

    private static string BuildFlightRoute(
        string origCity,
        string origCode,
        string destCity,
        string destCode,
        string depIso,
        string? retIso,
        bool isRoundTrip,
        int adults,
        int children,
        int infants,
        string cabinDisplay,
        string? refId = null,
        string? selectFlightKey = null,
        string? selectFlightNo = null,
        string? selectFlightDep = null)
    {
        var travellers = FormatTravellers(adults, children, infants);
        var parts = new List<string>
        {
            $"source={Uri.EscapeDataString($"{origCity} ({origCode})")}",
            $"destination={Uri.EscapeDataString($"{destCity} ({destCode})")}",
            $"fromCode={Uri.EscapeDataString(origCode)}",
            $"toCode={Uri.EscapeDataString(destCode)}",
            $"departureDate={depIso}",
            $"tripType={(isRoundTrip ? "twoway" : "oneway")}",
            $"adults={adults}",
            $"children={children}",
            $"infants={infants}",
            $"travellers={Uri.EscapeDataString(travellers)}",
            $"cabinClass={Uri.EscapeDataString(cabinDisplay)}"
        };
        if (isRoundTrip && !string.IsNullOrWhiteSpace(retIso)) parts.Add($"returnDate={retIso}");
        if (!string.IsNullOrWhiteSpace(refId)) parts.Add($"selectionRef={Uri.EscapeDataString(refId)}");
        if (!string.IsNullOrWhiteSpace(selectFlightKey)) parts.Add($"selectFlight={Uri.EscapeDataString(selectFlightKey)}");
        if (!string.IsNullOrWhiteSpace(selectFlightNo)) parts.Add($"selectFlightNo={Uri.EscapeDataString(selectFlightNo)}");
        if (!string.IsNullOrWhiteSpace(selectFlightDep)) parts.Add($"selectFlightDep={Uri.EscapeDataString(selectFlightDep)}");
        return $"/search/flights?{string.Join("&", parts)}";
    }

    private static TravelAssistantActionDto BuildFlightNavAction(
        string origCity,
        string origCode,
        string destCity,
        string destCode,
        string depIso,
        string? retIso,
        bool isRoundTrip,
        int adults,
        int children,
        int infants,
        string cabinDisplay) => new()
    {
        Type = "navigate",
        Label = $"View Flights on PickNBook ({origCode} → {destCode})",
        Route = BuildFlightRoute(origCity, origCode, destCity, destCode, depIso, retIso, isRoundTrip, adults, children, infants, cabinDisplay),
        Vertical = "flight"
    };

    private static string FormatTravellers(int adults, int children, int infants)
    {
        var parts = new List<string> { adults == 1 ? "1 Adult" : $"{adults} Adults" };
        if (children > 0) parts.Add(children == 1 ? "1 Child" : $"{children} Children");
        if (infants > 0) parts.Add(infants == 1 ? "1 Infant" : $"{infants} Infants");
        return string.Join(", ", parts);
    }
}
