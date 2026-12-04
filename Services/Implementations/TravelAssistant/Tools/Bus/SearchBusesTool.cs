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
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;

public class SearchBusesTool : ITravelAssistantTool
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5) + TimeSpan.FromMinutes(30);

    private readonly ISrdvBusService _busService;
    private readonly BusCityCacheService _busCityCache;
    private readonly AppDbContext _dbContext;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<SearchBusesTool> _logger;

    public SearchBusesTool(
        ISrdvBusService busService,
        BusCityCacheService busCityCache,
        AppDbContext dbContext,
        IOptions<TravelAssistantSettings> settings,
        ILogger<SearchBusesTool> logger)
    {
        _busService = busService;
        _busCityCache = busCityCache;
        _dbContext = dbContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "search_buses";
    public string Description => "Search live buses between two Indian cities on a given date using PickNBook's bus supplier (read-only). Supports filtering by AC/Non-AC, Sleeper/Seater, departure period, arrival cutoff, and max budget.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["origin"] = new() { Type = Type.String, Description = "Departure city name, e.g. Hyderabad." },
            ["destination"] = new() { Type = Type.String, Description = "Arrival city name, e.g. Bangalore or Bengaluru." },
            ["travelDate"] = new() { Type = Type.String, Description = "Journey date in YYYY-MM-DD format (or today/tomorrow)." },
            ["departurePeriod"] = new() { Type = Type.String, Description = "Optional time filter: morning, afternoon, evening, or night." },
            ["busType"] = new() { Type = Type.String, Description = "Optional bus comfort filter: AC or Non-AC." },
            ["seatType"] = new() { Type = Type.String, Description = "Optional seat preference: sleeper or seater." },
            ["maxPrice"] = new() { Type = Type.Number, Description = "Optional maximum fare in INR." },
            ["arriveBeforeTime"] = new() { Type = Type.String, Description = "Optional arrival cutoff time like 07:00." }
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

        var dateRaw = TravelAssistantToolHelpers.GetString(arguments, "travelDate");
        if (string.IsNullOrWhiteSpace(dateRaw)) dateRaw = session.TravelDate ?? string.Empty;

        if (string.IsNullOrWhiteSpace(originRaw) || string.IsNullOrWhiteSpace(destRaw))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "MISSING_LOCATIONS",
                SummaryForModel = "Both origin and destination cities are required to search buses."
            };
        }

        if (!TravelAssistantToolHelpers.TryResolveTravelDate(dateRaw, todayIst, out var journeyDate, out var dateErr))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "INVALID_DATE",
                SummaryForModel = dateErr
            };
        }

        var fromResolution = ResolveBusCity(originRaw);
        var toResolution = ResolveBusCity(destRaw);

        if (fromResolution.CityId <= 0 || toResolution.CityId <= 0)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "INVALID_LOCATION",
                SummaryForModel = fromResolution.CityId <= 0
                    ? $"Could not find a supported bus city matching '{originRaw}'."
                    : $"Could not find a supported bus city matching '{destRaw}'."
            };
        }

        if (fromResolution.CityId == toResolution.CityId)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "SAME_ORIGIN_DESTINATION",
                SummaryForModel = "Origin and destination cities cannot be the same."
            };
        }

        var departurePeriod = TravelAssistantToolHelpers.GetString(arguments, "departurePeriod");
        var busTypeFilter = TravelAssistantToolHelpers.GetString(arguments, "busType");
        var seatTypeFilter = TravelAssistantToolHelpers.GetString(arguments, "seatType");
        var maxPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "maxPrice") ?? session.PreferredBudget;
        var arriveBefore = TravelAssistantToolHelpers.GetString(arguments, "arriveBeforeTime");

        var journeyDateIso = journeyDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        string rawJson;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            rawJson = await _busService.SearchBusesProxyAsync(new BusSearchProxyRequestDto
            {
                FromCityCode = fromResolution.CityId,
                ToCityCode = toResolution.CityId,
                DepartDate = journeyDateIso
            }).WaitAsync(timeoutCts.Token);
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
                SummaryForModel = "Bus search timed out while contacting the supplier."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "TravelAssistant Bus search failed.");
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "bus",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Unable to search buses right now due to a temporary supplier error."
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
                Vertical = "bus",
                ErrorCode = "INVALID_SUPPLIER_RESPONSE",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Received an unreadable response from the bus supplier."
            };
        }

        var errorCodeStr = root?["Error"]?["ErrorCode"]?.ToString();
        if (!string.IsNullOrWhiteSpace(errorCodeStr) && errorCodeStr != "0")
        {
            var errMsg = root?["Error"]?["ErrorMessage"]?.ToString() ?? "No buses found.";
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "bus",
                ResultType = "busSearchResults",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = Array.Empty<BusSearchCardDto>(),
                Actions = new() { BuildSearchNavAction(fromResolution.CityName, fromResolution.CityId, toResolution.CityName, toResolution.CityId, journeyDateIso) },
                SummaryForModel = $"Supplier returned no buses ({errMsg})."
            };
        }

        var resultArray = root?["Result"] as JsonArray;
        var traceId = root?["TraceId"]?.ToString() ?? string.Empty;
        var (seaterMarkup, sleeperMarkup) = await LoadBusMarkupsSafeAsync(cancellationToken);

        var allCards = new List<(BusSearchCardDto Card, StoredSupplierReferenceDto Ref)>();
        var cutoffIst = DateTime.UtcNow.Add(IndiaOffset).AddMinutes(15);

        if (resultArray != null)
        {
            foreach (var busNode in resultArray)
            {
                if (busNode == null) continue;

                var depStr = busNode["DepartureTime"]?.ToString() ?? string.Empty;
                if (journeyDate == todayIst && !string.IsNullOrWhiteSpace(depStr) && DateTime.TryParse(depStr, out var parsedDep))
                {
                    var fullDep = parsedDep.Year > 2000
                        ? parsedDep
                        : new DateTime(journeyDate.Year, journeyDate.Month, journeyDate.Day, parsedDep.Hour, parsedDep.Minute, parsedDep.Second);
                    if (fullDep < cutoffIst) continue;
                }

                var isSleeper = string.Equals(busNode["Sleeper"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var isSeater = string.Equals(busNode["Seater"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var busTypeStr = busNode["BusType"]?.ToString() ?? string.Empty;
                var isAc = InferIsAc(busNode, busTypeStr);
                if (!isSleeper && busTypeStr.Contains("sleeper", StringComparison.OrdinalIgnoreCase)) isSleeper = true;
                if (!isSeater && busTypeStr.Contains("seater", StringComparison.OrdinalIgnoreCase)) isSeater = true;

                decimal fare = ComputeB2CBusDisplayFare(busNode, isSleeper, isSeater, seaterMarkup, sleeperMarkup);
                if (fare <= 0) continue;

                var arrStr = busNode["ArrivalTime"]?.ToString() ?? string.Empty;
                var durationMin = TravelAssistantToolHelpers.ComputeDurationMinutes(depStr, arrStr);
                var operatorName = busNode["TravelsName"]?.ToString() ?? busNode["OperatorName"]?.ToString() ?? "Bus Operator";

                int? seats = null;
                if (int.TryParse(busNode["AvailableSeats"]?.ToString(), out var avSeats)) seats = avSeats;

                var bpPreview = ExtractPointPreview(busNode["BoardingPointsDetails"] ?? busNode["BoardingPoints"]);
                var dpPreview = ExtractPointPreview(busNode["DroppingPointsDetails"] ?? busNode["DroppingPoints"]);
                var cancelSummary = ExtractCancellationSummary(busNode);

                var resIdx = busNode["ResultIndex"]?.ToString() ?? string.Empty;
                var busTrace = busNode["TraceId"]?.ToString();
                if (string.IsNullOrWhiteSpace(busTrace)) busTrace = traceId;
                long srdvIdx = long.TryParse(busNode["SrdvIndex"]?.ToString(), out var si) ? si : 0L;
                var bpDpRequired = string.Equals(busNode["BpDpSeatLayout"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase);

                var card = new BusSearchCardDto
                {
                    OperatorName = operatorName,
                    BusType = busTypeStr,
                    IsAc = isAc,
                    IsSleeper = isSleeper,
                    IsSeater = isSeater,
                    Origin = fromResolution.CityName,
                    Destination = toResolution.CityName,
                    TravelDate = journeyDateIso,
                    DepartureTime = depStr,
                    ArrivalTime = arrStr,
                    DurationMinutes = durationMin,
                    Duration = durationMin.HasValue ? TravelAssistantToolHelpers.FormatDuration(durationMin.Value) : null,
                    Fare = Math.Round(fare, 2),
                    Currency = "INR",
                    AvailableSeats = seats,
                    BoardingPointsPreview = bpPreview,
                    DroppingPointsPreview = dpPreview,
                    CancellationSummary = cancelSummary
                };

                var refObj = new StoredSupplierReferenceDto
                {
                    Vertical = "bus",
                    TraceId = busTrace,
                    ResultIndex = resIdx,
                    SrdvIndex = srdvIdx,
                    BpDpSeatLayout = bpDpRequired,
                    Origin = fromResolution.CityName,
                    Destination = toResolution.CityName,
                    OriginId = fromResolution.CityId.ToString(CultureInfo.InvariantCulture),
                    DestinationId = toResolution.CityId.ToString(CultureInfo.InvariantCulture),
                    TravelDate = journeyDateIso,
                    DepartureTime = depStr,
                    OperatorName = operatorName,
                    DisplayTitle = operatorName,
                    Fare = card.Fare
                };

                allCards.Add((card, refObj));
            }
        }

        // Apply requested filters deterministically
        var filtered = allCards.Where(item =>
        {
            var c = item.Card;
            if (!string.IsNullOrWhiteSpace(busTypeFilter))
            {
                var bt = busTypeFilter.Trim().ToLowerInvariant();
                if (bt == "ac" && c.IsAc != true) return false;
                if (bt is "non-ac" or "nonac" or "non ac" && c.IsAc == true) return false;
            }
            if (!string.IsNullOrWhiteSpace(seatTypeFilter))
            {
                var st = seatTypeFilter.Trim().ToLowerInvariant();
                if (st.Contains("sleeper") && c.IsSleeper != true) return false;
                if (st.Contains("seater") && c.IsSeater != true) return false;
            }
            if (maxPrice.HasValue && maxPrice.Value > 0 && c.Fare > maxPrice.Value) return false;
            if (!TravelAssistantToolHelpers.MatchesDeparturePeriod(c.DepartureTime, departurePeriod)) return false;
            if (!TravelAssistantToolHelpers.MatchesArriveBefore(c.ArrivalTime, arriveBefore)) return false;
            return true;
        })
        .OrderBy(item => item.Card.Fare)
        .ToList();

        var maxLimit = Math.Clamp(_settings.MaxSearchResultsReturned, 5, 25);
        var limited = filtered.Take(maxLimit).ToList();

        var finalCards = new List<BusSearchCardDto>();
        // Store ALL filtered cards (up to 30) in ResultReferences so comparison/follow-up works smoothly
        session.TravelContext.LastBusResults.Clear();
        foreach (var k in session.TravelContext.ResultReferences.Where(kv => kv.Value.Vertical == "bus").Select(kv => kv.Key).ToList())
        {
            session.TravelContext.ResultReferences.Remove(k);
        }

        for (int i = 0; i < Math.Min(filtered.Count, 30); i++)
        {
            var refId = $"bus_{i + 1}";
            var (card, refDto) = filtered[i];
            card.ResultRef = refId;
            card.NavigationRoute = BuildBusSearchRoute(
                fromResolution.CityName, fromResolution.CityId,
                toResolution.CityName, toResolution.CityId,
                journeyDateIso, refId, refDto.ResultIndex, refDto.OperatorName, refDto.DepartureTime);
            refDto.ResultRef = refId;

            session.TravelContext.ResultReferences[refId] = refDto;
            if (i < maxLimit) finalCards.Add(card);
        }

        session.ActiveVertical = "bus";
        session.Origin = fromResolution.CityName;
        session.Destination = toResolution.CityName;
        session.TravelDate = journeyDateIso;
        session.SelectedResultRef = null;
        if (maxPrice.HasValue && maxPrice.Value > 0) session.PreferredBudget = maxPrice.Value;
        if (!string.IsNullOrWhiteSpace(seatTypeFilter) || !string.IsNullOrWhiteSpace(busTypeFilter))
        {
            session.PreferredTravelType = string.Join(" ", new[] { busTypeFilter, seatTypeFilter }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }
        session.TravelContext.LastBusTraceId = traceId;
        session.TravelContext.LastBusFromCityId = fromResolution.CityId.ToString(CultureInfo.InvariantCulture);
        session.TravelContext.LastBusToCityId = toResolution.CityId.ToString(CultureInfo.InvariantCulture);
        session.TravelContext.LastBusResults = filtered.Take(30).Select(x => x.Card).ToList();
        session.TravelContext.LastSearchCriteria = new TravelSearchRequestDto
        {
            Vertical = "bus",
            Origin = fromResolution.CityName,
            Destination = toResolution.CityName,
            TravelDate = journeyDateIso,
            DeparturePeriod = string.IsNullOrWhiteSpace(departurePeriod) ? null : departurePeriod,
            BusType = string.IsNullOrWhiteSpace(busTypeFilter) ? null : busTypeFilter,
            SeatType = string.IsNullOrWhiteSpace(seatTypeFilter) ? null : seatTypeFilter,
            MaxPrice = maxPrice,
            ArriveBeforeTime = string.IsNullOrWhiteSpace(arriveBefore) ? null : arriveBefore
        };

        var searchNavAction = BuildSearchNavAction(fromResolution.CityName, fromResolution.CityId, toResolution.CityName, toResolution.CityId, journeyDateIso);

        var summaryPayload = new
        {
            origin = fromResolution.CityName,
            destination = toResolution.CityName,
            travelDate = journeyDateIso,
            totalFound = filtered.Count,
            shownCount = finalCards.Count,
            buses = finalCards.Select(b => new
            {
                b.ResultRef,
                b.OperatorName,
                b.BusType,
                b.DepartureTime,
                b.ArrivalTime,
                b.Duration,
                b.Fare,
                b.AvailableSeats,
                b.BoardingPointsPreview
            })
        };

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = "bus",
            ResultType = "busSearchResults",
            SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
            Data = finalCards,
            Actions = new() { searchNavAction },
            QuickReplies = finalCards.Count > 0
                ? new() { "Show cheapest bus", "Show boarding points for first", "Show AC sleeper buses" }
                : new() { "Remove price filter", "Search next day", "Show flights on this route" },
            SummaryForModel = finalCards.Count > 0
                ? $"Found {filtered.Count} matching buses from {fromResolution.CityName} to {toResolution.CityName} on {journeyDateIso}."
                : $"Found 0 buses matching the requested filters from {fromResolution.CityName} to {toResolution.CityName} on {journeyDateIso}.",
            StructuredPayloadForModel = summaryPayload
        };
    }

    private (long CityId, string CityName) ResolveBusCity(string raw)
    {
        var clean = TravelAssistantToolHelpers.CleanCityName(raw);
        if (string.IsNullOrWhiteSpace(clean)) return (0, string.Empty);

        // Try exact cache code lookup first
        var codeStr = _busCityCache.MapCityNameToCode(clean);
        if (long.TryParse(codeStr, out var directCode) && directCode > 0 && _busCityCache.IsValidCity(directCode))
        {
            return (directCode, _busCityCache.MapCityCodeToName(codeStr));
        }

        // Try Bengaluru <-> Bangalore common alias
        if (clean.Equals("Bangalore", StringComparison.OrdinalIgnoreCase))
        {
            var blrCode = _busCityCache.MapCityNameToCode("Bengaluru");
            if (long.TryParse(blrCode, out var blrId) && blrId > 0) return (blrId, _busCityCache.MapCityCodeToName(blrCode));
        }
        else if (clean.Equals("Bengaluru", StringComparison.OrdinalIgnoreCase))
        {
            var blrCode = _busCityCache.MapCityNameToCode("Bangalore");
            if (long.TryParse(blrCode, out var blrId) && blrId > 0) return (blrId, _busCityCache.MapCityCodeToName(blrCode));
        }

        // Search fuzzy suggestions via BusCityCacheService
        var matches = _busCityCache.SearchCities(clean, 5);
        var best = matches.FirstOrDefault();
        if (best != null && long.TryParse(best.SearchCityId ?? best.CityId ?? best.CityCode, out var bestId) && bestId > 0)
        {
            return (bestId, best.CityName);
        }

        return (0, clean);
    }

    private async Task<(BusMarkupSetting? Seater, BusMarkupSetting? Sleeper)> LoadBusMarkupsSafeAsync(CancellationToken ct)
    {
        try
        {
            var active = await _dbContext.BusMarkupSettings
                .AsNoTracking()
                .Where(x => x.Status == "Active")
                .ToListAsync(ct);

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

    private static bool InferIsAc(JsonNode busNode, string busType)
    {
        if (bool.TryParse(busNode["AC"]?.ToString(), out var acFlag)) return acFlag;
        var lower = busType.ToLowerInvariant();
        if (lower.Contains("non-ac") || lower.Contains("non ac") || lower.Contains("nonac")) return false;
        return lower.Contains("a/c") || Regex.IsMatch(lower, @"\bac\b") || lower.Contains("volvo") || lower.Contains("scania");
    }

    private static decimal ComputeB2CBusDisplayFare(
        JsonNode busNode,
        bool isSleeper,
        bool isSeater,
        BusMarkupSetting? seaterMarkup,
        BusMarkupSetting? sleeperMarkup)
    {
        var priceNode = busNode["Price"];
        JsonArray? priceArr = priceNode as JsonArray;
        if (priceArr == null && priceNode is JsonObject singlePriceObj)
        {
            priceArr = new JsonArray(singlePriceObj.DeepClone());
        }

        if (priceArr != null && priceArr.Count > 0)
        {
            decimal minBase = decimal.MaxValue;
            decimal maxBase = priceArr.Max(p => decimal.TryParse(p?["BaseFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var b) ? b : 0m);
            decimal markupForLowest = 0m;

            foreach (var pNode in priceArr)
            {
                if (pNode != null && decimal.TryParse(pNode["BaseFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var bf) && bf > 0)
                {
                    var activeMarkup = (isSleeper && isSeater)
                        ? (bf >= maxBase ? sleeperMarkup : seaterMarkup)
                        : (isSleeper ? sleeperMarkup : (isSeater ? seaterMarkup : null));

                    decimal mk = 0m;
                    if (activeMarkup != null)
                    {
                        mk = activeMarkup.MarkupType.Equals("Percentage", StringComparison.OrdinalIgnoreCase)
                            ? bf * activeMarkup.Value / 100m
                            : activeMarkup.Value;
                    }

                    if (bf < minBase)
                    {
                        minBase = bf;
                        markupForLowest = mk;
                    }
                }
            }

            if (minBase < decimal.MaxValue)
            {
                return minBase + markupForLowest;
            }
        }

        if (decimal.TryParse(busNode["B2CDisplayFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var b2c) && b2c > 0) return b2c;
        if (decimal.TryParse(busNode["DisplayFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var disp) && disp > 0) return disp;
        return 0m;
    }

    private static List<string> ExtractPointPreview(JsonNode? arrNode)
    {
        var list = new List<string>();
        if (arrNode is JsonArray arr)
        {
            foreach (var item in arr.Take(4))
            {
                var name = item?["CityPointName"]?.ToString() ?? item?["CityPointLocation"]?.ToString() ?? item?["Name"]?.ToString();
                var time = item?["CityPointTime"]?.ToString() ?? item?["Time"]?.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    list.Add(string.IsNullOrWhiteSpace(time) ? name.Trim() : $"{name.Trim()} ({time.Trim()})");
                }
            }
        }
        return list;
    }

    private static string? ExtractCancellationSummary(JsonNode busNode)
    {
        if (busNode["CancellationPolicies"] is JsonArray policyArr && policyArr.Count > 0)
        {
            var first = policyArr[0];
            var policyStr = first?["PolicyString"]?.ToString();
            if (!string.IsNullOrWhiteSpace(policyStr)) return policyStr;
            var charge = first?["CancellationCharge"]?.ToString();
            var timeBefore = first?["TimeBeforeDept"]?.ToString();
            if (!string.IsNullOrWhiteSpace(charge)) return $"Cancellation charge starts at {charge} ({timeBefore})";
        }
        return busNode["CancellationPolicy"]?.ToString();
    }

    private static string BuildBusSearchRoute(
        string fromName,
        long fromId,
        string toName,
        long toId,
        string dateIso,
        string? refId = null,
        string? selectBusKey = null,
        string? selectBusName = null,
        string? selectBusDep = null)
    {
        var q = $"source={Uri.EscapeDataString(fromName)}&sourceId={fromId}&destination={Uri.EscapeDataString(toName)}&destinationId={toId}&departureDate={dateIso}&tripType=oneway";
        if (!string.IsNullOrWhiteSpace(refId)) q += $"&selectionRef={Uri.EscapeDataString(refId)}";
        if (!string.IsNullOrWhiteSpace(selectBusKey)) q += $"&selectBus={Uri.EscapeDataString(selectBusKey)}";
        if (!string.IsNullOrWhiteSpace(selectBusName)) q += $"&selectBusName={Uri.EscapeDataString(selectBusName)}";
        if (!string.IsNullOrWhiteSpace(selectBusDep)) q += $"&selectBusDep={Uri.EscapeDataString(selectBusDep)}";
        return $"/search/buses?{q}";
    }

    private static TravelAssistantActionDto BuildSearchNavAction(string fromName, long fromId, string toName, long toId, string dateIso) => new()
    {
        Type = "navigate",
        Label = $"View Buses on PickNBook ({fromName} → {toName})",
        Route = BuildBusSearchRoute(fromName, fromId, toName, toId, dateIso),
        Vertical = "bus"
    };
}
