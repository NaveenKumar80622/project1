using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;

public class GetFlightFareQuoteTool : ITravelAssistantTool
{
    private readonly ISrdvFlightService _flightService;
    private readonly IFlightPricingService _pricingService;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<GetFlightFareQuoteTool> _logger;

    public GetFlightFareQuoteTool(
        ISrdvFlightService flightService,
        IFlightPricingService pricingService,
        IOptions<TravelAssistantSettings> settings,
        ILogger<GetFlightFareQuoteTool> logger)
    {
        _flightService = flightService;
        _pricingService = pricingService;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "get_flight_fare_quote";
    public string Description => "Get live read-only fare quote breakdown, baggage allowance, and optional SSR meal/baggage prices for a flight from the current session.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["resultRef"] = new() { Type = Type.String, Description = "Flight reference ID like flt_1, flt_2, or natural reference like shortest/cheapest." },
            ["includeSsr"] = new() { Type = Type.Boolean, Description = "Whether to also fetch read-only SSR baggage and meal options." }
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
        var includeSsr = TravelAssistantToolHelpers.GetBool(arguments, "includeSsr") ?? true;

        var storedRef = TravelAssistantToolHelpers.ResolveResultReference(session, rawRef, "flight");
        if (storedRef == null || !long.TryParse(storedRef.TraceId, out var traceId) || traceId <= 0 || string.IsNullOrWhiteSpace(storedRef.ResultIndex))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "INVALID_RESULT_REF",
                SummaryForModel = "No matching flight result found in the current session. Please search flights first."
            };
        }

        session.SelectedResultRef = storedRef.ResultRef;
        var card = session.TravelContext.LastFlightResults.FirstOrDefault(f => f.ResultRef == storedRef.ResultRef);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            var quoteRaw = await _flightService.GetFareQuoteRawAsync(new AirFareQuoteRequestDto
            {
                TraceId = traceId,
                ResultIndex = storedRef.ResultIndex
            }).WaitAsync(timeoutCts.Token);

            var root = JsonNode.Parse(quoteRaw);
            var responseObj = root?["Response"] ?? root;
            var errCode = responseObj?["Error"]?["ErrorCode"]?.ToString();
            if (!string.IsNullOrWhiteSpace(errCode) && errCode != "0")
            {
                sw.Stop();
                var errMsg = responseObj?["Error"]?["ErrorMessage"]?.ToString() ?? "Fare quote unavailable.";
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "flight",
                    ErrorCode = "SUPPLIER_ERROR",
                    SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                    SummaryForModel = $"Supplier fare quote returned an error: {errMsg}"
                };
            }

            var result = responseObj?["Results"];
            if (result is JsonArray resultArr && resultArr.Count > 0)
            {
                result = resultArr[0];
            }
            var fareObj = result?["Fare"];
            if (fareObj == null && result?["FareDataMultiple"] is JsonArray fdm && fdm.Count > 0)
            {
                fareObj = fdm[0]?["Fare"] ?? fdm[0];
            }
            decimal baseFare = decimal.TryParse(fareObj?["BaseFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var bf) ? bf : 0m;
            decimal tax = decimal.TryParse(fareObj?["Tax"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var tx) ? tx : 0m;
            decimal supplierTotal = decimal.TryParse(fareObj?["PublishedFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var pf) && pf > 0
                ? pf
                : (decimal.TryParse(fareObj?["OfferedFare"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var of) && of > 0 ? of : (baseFare + tax));
            decimal finalFare = supplierTotal;

            JsonArray? segs = null;
            if (result?["Segments"] is JsonArray topSegs)
            {
                segs = topSegs[0] as JsonArray ?? topSegs;
            }
            else if (result?["FareDataMultiple"] is JsonArray fdmSeg && fdmSeg.Count > 0)
            {
                segs = (fdmSeg[0]?["FareSegments"] ?? fdmSeg[0]?["Segments"]) as JsonArray;
            }
            var firstSeg = segs?.FirstOrDefault();
            var lastSeg = segs?.LastOrDefault();
            var airlineCode = firstSeg?["Airline"]?["AirlineCode"]?.ToString() ?? card?.AirlineCode ?? string.Empty;
            var airlineName = firstSeg?["Airline"]?["AirlineName"]?.ToString() ?? card?.Airline ?? string.Empty;
            var origin = firstSeg?["Origin"]?["Airport"]?["AirportCode"]?.ToString() ?? card?.Origin ?? string.Empty;
            var dest = lastSeg?["Destination"]?["Airport"]?["AirportCode"]?.ToString() ?? card?.Destination ?? string.Empty;

            var depTimeRaw = (firstSeg?["DepTime"] ?? firstSeg?["Origin"]?["DepTime"])?.ToString() ?? card?.DepartureTime;
            var depDt = DateTime.TryParse(depTimeRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDep)
                ? parsedDep
                : (DateTime.TryParse(storedRef.TravelDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fallbackDep)
                    ? fallbackDep
                    : DateTime.UtcNow);

            var cleanCabin = NormalizeCabinClass(firstSeg?["CabinClass"]?.ToString(), storedRef.CabinClass ?? card?.CabinClass);

            try
            {
                var tripType = storedRef.TripType == "twoway" ? TripType.RoundTrip : TripType.OneWay;
                var breakdown = await _pricingService.CalculatePricingAsync(
                    baseFare,
                    tax,
                    airlineCode,
                    airlineName,
                    origin,
                    dest,
                    depDt,
                    cleanCabin,
                    tripType,
                    Math.Max(1, storedRef.Adults + storedRef.Children + storedRef.Infants),
                    null,
                    session.UserId?.ToString() ?? string.Empty);
                if (breakdown.FinalAmount > 0) finalFare = breakdown.FinalAmount;
            }
            catch { /* fallback */ }

            var ssrOptions = new List<FlightSsrOptionDto>();
            if (includeSsr)
            {
                try
                {
                    var ssrIdx = storedRef.ResultIndex.Contains(',')
                        ? storedRef.ResultIndex.Split(',')[0].Trim()
                        : storedRef.ResultIndex;
                    var ssrRaw = await _flightService.GetSSRRawAsync(new AirFareRuleRequestDto
                    {
                        EndUserIp = "127.0.0.1",
                        SrdvType = storedRef.SrdvType ?? string.Empty,
                        SrdvIndex = storedRef.SrdvIndex?.ToString() ?? string.Empty,
                        TraceId = traceId,
                        ResultIndex = ssrIdx
                    }).WaitAsync(timeoutCts.Token);

                    ssrOptions = ParseSsrOptions(ssrRaw);
                }
                catch (Exception ssrEx)
                {
                    _logger.LogDebug(ssrEx, "Optional SSR lookup skipped for {ResultRef}.", storedRef.ResultRef);
                }
            }

            sw.Stop();

            bool isPriceChanged = bool.TryParse(result?["IsPriceChanged"]?.ToString(), out var pc) && pc;
            bool? isRefundable = bool.TryParse(result?["IsRefundable"]?.ToString(), out var ir) ? ir : card?.IsRefundable;
            var baggage = firstSeg?["Baggage"]?.ToString() ?? card?.CheckInBaggage;
            var cabinBag = firstSeg?["CabinBaggage"]?.ToString() ?? card?.CabinBaggage;
            var route = card?.NavigationRoute ?? "/search/flights";

            var quoteCard = new FlightFareQuoteCardDto
            {
                ResultRef = storedRef.ResultRef,
                Airline = string.IsNullOrWhiteSpace(airlineName) ? (card?.Airline ?? "Flight") : airlineName,
                Origin = origin,
                Destination = dest,
                IsAvailable = true,
                IsPriceChanged = isPriceChanged,
                BaseFare = Math.Round(baseFare, 2),
                Taxes = Math.Round(finalFare - baseFare > 0 ? finalFare - baseFare : tax, 2),
                FinalFare = Math.Round(finalFare > 0 ? finalFare : (card?.Fare ?? storedRef.Fare), 2),
                Currency = "INR",
                IsRefundable = isRefundable,
                BaggageAllowance = baggage,
                CabinBaggage = cabinBag,
                SsrOptions = ssrOptions,
                NavigationRoute = route
            };

            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "flight",
                ResultType = "flightFareQuote",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = quoteCard,
                Actions = new()
                {
                    new TravelAssistantActionDto
                    {
                        Type = "navigate",
                        Label = $"Continue with {quoteCard.Airline} on PickNBook",
                        Route = route,
                        Vertical = "flight",
                        ResultRef = storedRef.ResultRef
                    }
                },
                QuickReplies = new()
                {
                    $"Check fare rules for {storedRef.ResultRef}",
                    $"View seat map for {storedRef.ResultRef}",
                    "Continue on PickNBook"
                },
                SummaryForModel = $"Fare quote for {quoteCard.Airline} ({storedRef.ResultRef}): Final fare INR {quoteCard.FinalFare}, priceChanged={quoteCard.IsPriceChanged}, refundable={quoteCard.IsRefundable?.ToString() ?? "check fare rules"}, baggage={quoteCard.BaggageAllowance ?? "as per airline"}, SSR options={ssrOptions.Count}.",
                StructuredPayloadForModel = quoteCard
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
                SummaryForModel = "Flight fare quote timed out."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "GetFlightFareQuote failed for {ResultRef}.", storedRef.ResultRef);
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "flight",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Could not fetch live fare quote due to a supplier error."
            };
        }
    }

    private static string NormalizeCabinClass(string? segmentCabinCode, string? storedCabin)
    {
        switch ((segmentCabinCode ?? string.Empty).Trim())
        {
            case "2": return "Economy";
            case "3": return "PremiumEconomy";
            case "4": return "Business";
            case "5": return "PremiumBusiness";
            case "6": return "First";
        }
        return (storedCabin ?? "Economy").Trim().ToLowerInvariant() switch
        {
            "premium economy" or "premiumeconomy" => "PremiumEconomy",
            "business" => "Business",
            "premium business" or "premiumbusiness" => "PremiumBusiness",
            "first" => "First",
            _ => "Economy"
        };
    }

    private static List<FlightSsrOptionDto> ParseSsrOptions(string ssrRaw)
    {
        var list = new List<FlightSsrOptionDto>();
        var root = JsonNode.Parse(ssrRaw);
        var resp = root?["Response"] ?? root;
        var results = resp?["Results"] ?? resp;

        void AddItems(JsonNode? node, string type)
        {
            if (node is not JsonArray arr) return;
            foreach (var group in arr)
            {
                var items = group is JsonArray inner ? inner : new JsonArray(group?.DeepClone());
                foreach (var item in items)
                {
                    if (item == null) continue;
                    var desc = item["Description"]?.ToString() ?? item["AirlineDescription"]?.ToString() ?? item["Weight"]?.ToString() ?? string.Empty;
                    var code = item["Code"]?.ToString() ?? string.Empty;
                    decimal.TryParse(item["Price"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var price);
                    if (!string.IsNullOrWhiteSpace(desc) || !string.IsNullOrWhiteSpace(code))
                    {
                        list.Add(new FlightSsrOptionDto
                        {
                            Type = type,
                            Code = code,
                            Description = string.IsNullOrWhiteSpace(desc) ? code : desc,
                            Price = price,
                            Currency = "INR"
                        });
                    }
                    if (list.Count >= 12) return;
                }
            }
        }

        AddItems(results?["Baggage"], "Baggage");
        AddItems(results?["MealDynamic"], "Meal");
        return list;
    }
}
