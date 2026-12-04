using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;

public class SearchHotelsTool : ITravelAssistantTool
{
    private readonly IHotelService _hotelService;
    private readonly IPlacesService _placesService;
    private readonly AppDbContext _dbContext;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<SearchHotelsTool> _logger;

    public SearchHotelsTool(
        IHotelService hotelService,
        IPlacesService placesService,
        AppDbContext dbContext,
        IOptions<TravelAssistantSettings> settings,
        ILogger<SearchHotelsTool> logger)
    {
        _hotelService = hotelService;
        _placesService = placesService;
        _dbContext = dbContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Name => "search_hotels";
    public string Description => "Search live hotels in a destination city using PickNBook's SRDV Hotel V8 service (read-only). Supports filtering by star rating, budget, location area, meal plan, and free cancellation.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["city"] = new() { Type = Type.String, Description = "Destination city name, e.g. Hyderabad, Goa, Bengaluru." },
            ["checkIn"] = new() { Type = Type.String, Description = "Check-in date in YYYY-MM-DD format (or today/tomorrow)." },
            ["checkOut"] = new() { Type = Type.String, Description = "Check-out date in YYYY-MM-DD format." },
            ["nights"] = new() { Type = Type.Integer, Description = "Optional number of nights if checkOut is omitted (1-30)." },
            ["rooms"] = new() { Type = Type.Integer, Description = "Number of rooms (1-4)." },
            ["adults"] = new() { Type = Type.Integer, Description = "Total adult guests (1-9)." },
            ["children"] = new() { Type = Type.Integer, Description = "Total child guests (0-6)." },
            ["minRating"] = new() { Type = Type.Number, Description = "Optional minimum star rating (1-5)." },
            ["maxPrice"] = new() { Type = Type.Number, Description = "Optional max price per night (or total) in INR." },
            ["freeCancellationOnly"] = new() { Type = Type.Boolean, Description = "Optional filter to verify and return hotels with free-cancellation rooms." },
            ["mealPlan"] = new() { Type = Type.String, Description = "Optional meal plan filter (e.g., breakfast)." },
            ["locationArea"] = new() { Type = Type.String, Description = "Optional locality/area keyword like Hitech City or Banjara Hills." }
        },
        Required = new List<string> { "city" }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var todayIst = TravelAssistantToolHelpers.TodayIst();

        var cityRaw = TravelAssistantToolHelpers.GetString(arguments, "city");
        if (string.IsNullOrWhiteSpace(cityRaw)) cityRaw = session.Destination ?? string.Empty;

        var checkInRaw = TravelAssistantToolHelpers.GetString(arguments, "checkIn");
        if (string.IsNullOrWhiteSpace(checkInRaw)) checkInRaw = session.TravelDate ?? string.Empty;

        var checkOutRaw = TravelAssistantToolHelpers.GetString(arguments, "checkOut");
        if (string.IsNullOrWhiteSpace(checkOutRaw)) checkOutRaw = session.ReturnDate ?? string.Empty;

        if (string.IsNullOrWhiteSpace(cityRaw))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "MISSING_CITY",
                SummaryForModel = "Destination city is required to search hotels."
            };
        }

        if (!TravelAssistantToolHelpers.TryResolveTravelDate(checkInRaw, todayIst, out var checkInDate, out var inErr))
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "INVALID_CHECKIN_DATE",
                SummaryForModel = inErr
            };
        }

        var nightsArg = TravelAssistantToolHelpers.GetInt(arguments, "nights");
        DateOnly checkOutDate;
        if (!string.IsNullOrWhiteSpace(checkOutRaw))
        {
            if (!TravelAssistantToolHelpers.TryResolveTravelDate(checkOutRaw, checkInDate, out checkOutDate, out var outErr))
            {
                return new TravelAssistantToolExecutionResult
                {
                    Success = false,
                    ToolName = Name,
                    Vertical = "hotel",
                    ErrorCode = "INVALID_CHECKOUT_DATE",
                    SummaryForModel = outErr
                };
            }
            if (checkOutDate <= checkInDate) checkOutDate = checkInDate.AddDays(1);
        }
        else
        {
            checkOutDate = checkInDate.AddDays(Math.Clamp(nightsArg ?? 1, 1, 30));
        }

        int nights = Math.Clamp(checkOutDate.DayNumber - checkInDate.DayNumber, 1, 30);
        checkOutDate = checkInDate.AddDays(nights);

        int adults = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "adults") ?? (session.Adults > 0 ? session.Adults : 2), 1, 9);
        int rooms = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "rooms") ?? (session.Rooms > 0 ? session.Rooms : 1), 1, 4);
        if (rooms > adults) rooms = adults;
        int children = Math.Clamp(TravelAssistantToolHelpers.GetInt(arguments, "children") ?? session.Children, 0, 6);
        var minRating = TravelAssistantToolHelpers.GetDouble(arguments, "minRating");
        var maxPrice = TravelAssistantToolHelpers.GetDecimal(arguments, "maxPrice") ?? session.PreferredBudget;
        var freeCancelOnly = TravelAssistantToolHelpers.GetBool(arguments, "freeCancellationOnly");
        var mealPlan = TravelAssistantToolHelpers.GetString(arguments, "mealPlan");
        var locationArea = TravelAssistantToolHelpers.GetString(arguments, "locationArea");

        var (cityId, cityName) = await ResolveHotelCityAsync(cityRaw, cancellationToken);
        if (cityId <= 0)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "INVALID_LOCATION",
                SummaryForModel = $"Could not find a supported hotel destination matching '{cityRaw}'."
            };
        }

        var roomGuests = BuildRoomGuests(rooms, adults, children);
        var checkInIso = checkInDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var checkOutIso = checkOutDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var req = new SrdvHotelSearchRequestDto
        {
            CityId = cityId,
            DestinationName = cityName,
            CheckInDate = checkInIso,
            CheckOutDate = checkOutIso,
            NoOfNights = nights,
            NoOfRooms = rooms.ToString(CultureInfo.InvariantCulture),
            RoomGuests = roomGuests,
            GuestNationality = "IN",
            PreferredCurrency = "INR",
            MinRating = minRating.HasValue ? ((int)Math.Floor(Math.Clamp(minRating.Value, 1, 5))).ToString(CultureInfo.InvariantCulture) : "0",
            MaxRating = "7"
        };

        PickNBookHotelSearchResponseDto supplierResponse;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 45)));

            supplierResponse = await _hotelService.SearchHotelsMultiLevelAsync(req).WaitAsync(timeoutCts.Token);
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
                SummaryForModel = "Hotel search timed out while contacting the supplier."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "TravelAssistant Hotel search failed.");
            return new TravelAssistantToolExecutionResult
            {
                Success = false,
                ToolName = Name,
                Vertical = "hotel",
                ErrorCode = "SUPPLIER_ERROR",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                SummaryForModel = "Hotel search failed due to a temporary supplier error."
            };
        }

        if (supplierResponse.Error != null && supplierResponse.Error.ErrorCode != 0)
        {
            sw.Stop();
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                ToolName = Name,
                Vertical = "hotel",
                ResultType = "hotelSearchResults",
                SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
                Data = Array.Empty<HotelSearchCardDto>(),
                Actions = new() { BuildHotelNavAction(cityName, cityId, checkInIso, checkOutIso, rooms, adults, children) },
                SummaryForModel = $"No hotels found in {cityName} ({supplierResponse.Error.ErrorMessage})."
            };
        }

        var rawTraceId = supplierResponse.TraceId?.ToString() ?? string.Empty;
        var results = supplierResponse.Results ?? new List<HotelSearchResultItemDto>();
        var candidates = new List<(HotelSearchCardDto Card, StoredSupplierReferenceDto Ref)>();

        foreach (var h in results)
        {
            decimal totalFare = h.Price?.B2CTotalPrice > 0 ? h.Price.B2CTotalPrice : h.OfferedFare;
            if (totalFare <= 0 && h.Price?.OfferedPrice > 0) totalFare = h.Price.OfferedPrice;
            if (totalFare <= 0) continue;

            decimal perNight = Math.Round(totalFare / nights, 2);

            if (minRating.HasValue && h.StarRating < minRating.Value) continue;
            if (!string.IsNullOrWhiteSpace(locationArea))
            {
                var locHay = $"{h.HotelAddress} {h.HotelLocation} {h.City} {h.HotelName}";
                if (!locHay.Contains(locationArea.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (maxPrice.HasValue && maxPrice.Value > 0 && perNight > maxPrice.Value && totalFare > maxPrice.Value)
            {
                continue;
            }

            var itemTrace = h.TraceId?.ToString() ?? rawTraceId;
            var roomSummary = h.Rooms != null && h.Rooms.Count > 0
                ? string.Join(", ", h.Rooms.Select(r => r.Cateogry).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().Take(3))
                : null;

            var facilities = h.Facilities?
                .SelectMany(f => f.FacilitiesNames ?? new List<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList() ?? new List<string>();

            var policyClean = TravelAssistantToolHelpers.StripHtml(h.HotelPolicy);
            bool? freeCancelFlag = null;
            if (!string.IsNullOrWhiteSpace(policyClean))
            {
                if (policyClean.Contains("free cancellation", StringComparison.OrdinalIgnoreCase) ||
                    policyClean.Contains("full refund", StringComparison.OrdinalIgnoreCase))
                {
                    freeCancelFlag = true;
                }
                else if (policyClean.Contains("non-refundable", StringComparison.OrdinalIgnoreCase) ||
                         policyClean.Contains("non refundable", StringComparison.OrdinalIgnoreCase))
                {
                    freeCancelFlag = false;
                }
            }

            var card = new HotelSearchCardDto
            {
                HotelName = h.HotelName,
                HotelCode = h.HotelCode,
                Location = !string.IsNullOrWhiteSpace(h.HotelLocation) ? h.HotelLocation : h.HotelAddress,
                City = string.IsNullOrWhiteSpace(h.City) ? cityName : h.City,
                StarRating = h.StarRating > 0 ? h.StarRating : null,
                CheckInDate = checkInIso,
                CheckOutDate = checkOutIso,
                Nights = nights,
                RoomCategorySummary = string.IsNullOrWhiteSpace(roomSummary) ? null : roomSummary,
                Price = Math.Round(totalFare, 2),
                PricePerNight = perNight,
                Currency = "INR",
                CancellationPolicySummary = string.IsNullOrWhiteSpace(policyClean) ? null : (policyClean.Length > 200 ? policyClean[..200] + "..." : policyClean),
                FreeCancellation = freeCancelFlag,
                ImageUrl = string.IsNullOrWhiteSpace(h.HotelPicture) ? null : h.HotelPicture,
                AmenitiesPreview = facilities
            };

            var refDto = new StoredSupplierReferenceDto
            {
                Vertical = "hotel",
                TraceId = itemTrace,
                ResultIndex = h.ResultIndex,
                SrdvIndex = long.TryParse(h.SrdvIndex, out var si) ? si : null,
                HotelCode = h.HotelCode,
                Destination = cityName,
                CityId = cityId.ToString(CultureInfo.InvariantCulture),
                TravelDate = checkInIso,
                ReturnDate = checkOutIso,
                Adults = adults,
                Children = children,
                Rooms = rooms,
                HotelName = h.HotelName,
                DisplayTitle = h.HotelName,
                Fare = card.Price
            };

            candidates.Add((card, refDto));
        }

        // If freeCancellationOnly or mealPlan requested and search-level metadata lacks room details,
        // verify candidate hotels concurrently via read-only GetHotelRoomAsync within a shared timeout budget.
        if ((freeCancelOnly == true || !string.IsNullOrWhiteSpace(mealPlan)) && candidates.Count > 0)
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 30)));
            using var gate = new SemaphoreSlim(3, 3);

            var probeTargets = candidates.OrderBy(c => c.Card.Price).Take(8).ToList();
            var probeTasks = probeTargets.Select(async item =>
            {
                var (card, refDto) = item;
                if (!long.TryParse(refDto.TraceId, out var rTid) || rTid <= 0 || string.IsNullOrWhiteSpace(refDto.ResultIndex))
                    return;

                await gate.WaitAsync(probeCts.Token);
                try
                {
                    var roomsResp = await _hotelService.GetHotelRoomAsync(rTid, refDto.ResultIndex).WaitAsync(probeCts.Token);
                    var allRooms = roomsResp?.GetHotelRoomResult?.HotelRoomsDetails?
                        .SelectMany(cat => cat.Rooms ?? new List<HotelRoomDetailItemDto>())
                        .ToList() ?? new List<HotelRoomDetailItemDto>();

                    if (allRooms.Count > 0)
                    {
                        var firstFree = allRooms.FirstOrDefault(r => r.FullRefundAllowed);
                        card.FreeCancellation = firstFree != null;
                        if (firstFree != null)
                        {
                            card.CancellationPolicySummary = string.IsNullOrWhiteSpace(firstFree.LastCancellationDate)
                                ? "Free cancellation available"
                                : $"Free cancellation until {firstFree.LastCancellationDate}";
                        }
                        var mealList = allRooms.Select(r => r.MealBasis).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().Take(2).ToList();
                        if (mealList.Count > 0) card.MealPlan = string.Join(", ", mealList);
                    }
                }
                catch
                {
                    // Ignore single hotel room probe error or per-probe timeout
                }
                finally
                {
                    gate.Release();
                }
            });

            try
            {
                await Task.WhenAll(probeTasks);
            }
            catch (OperationCanceledException)
            {
                // Probe budget reached; proceed with verified candidates collected so far
            }

            candidates = candidates.Where(c =>
            {
                if (freeCancelOnly == true && c.Card.FreeCancellation != true) return false;
                if (!string.IsNullOrWhiteSpace(mealPlan) &&
                    !(c.Card.MealPlan?.Contains(mealPlan, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
                return true;
            }).ToList();
        }

        sw.Stop();

        var sorted = candidates.OrderBy(c => c.Card.Price).ToList();
        var maxLimit = Math.Clamp(_settings.MaxSearchResultsReturned, 5, 25);
        var finalCards = new List<HotelSearchCardDto>();

        session.TravelContext.LastHotelResults.Clear();
        foreach (var k in session.TravelContext.ResultReferences.Where(kv => kv.Value.Vertical == "hotel").Select(kv => kv.Key).ToList())
        {
            session.TravelContext.ResultReferences.Remove(k);
        }

        for (int i = 0; i < Math.Min(sorted.Count, 30); i++)
        {
            var refId = $"htl_{i + 1}";
            var (card, refDto) = sorted[i];
            card.ResultRef = refId;
            card.NavigationRoute = BuildHotelRoute(cityName, cityId, checkInIso, checkOutIso, rooms, adults, children, refId, refDto.HotelCode ?? refDto.ResultIndex, refDto.HotelName);
            refDto.ResultRef = refId;

            session.TravelContext.ResultReferences[refId] = refDto;
            if (i < maxLimit) finalCards.Add(card);
        }

        session.ActiveVertical = "hotel";
        session.Destination = cityName;
        session.TravelDate = checkInIso;
        session.ReturnDate = checkOutIso;
        session.SelectedResultRef = null;
        session.Rooms = rooms;
        session.Adults = adults;
        session.Children = children;
        if (maxPrice.HasValue && maxPrice.Value > 0) session.PreferredBudget = maxPrice.Value;
        session.TravelContext.LastHotelTraceId = rawTraceId;
        session.TravelContext.LastHotelCityId = cityId.ToString(CultureInfo.InvariantCulture);
        session.TravelContext.LastHotelResults = sorted.Take(30).Select(x => x.Card).ToList();
        session.TravelContext.LastSearchCriteria = new TravelSearchRequestDto
        {
            Vertical = "hotel",
            Destination = cityName,
            TravelDate = checkInIso,
            ReturnDate = checkOutIso,
            Rooms = rooms,
            Adults = adults,
            Children = children,
            MinRating = minRating.HasValue ? (decimal)minRating.Value : null,
            MaxPrice = maxPrice,
            FreeCancellationOnly = freeCancelOnly,
            MealPlan = string.IsNullOrWhiteSpace(mealPlan) ? null : mealPlan,
            LocationArea = string.IsNullOrWhiteSpace(locationArea) ? null : locationArea
        };

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = "hotel",
            ResultType = "hotelSearchResults",
            SupplierLatencyMs = (int)sw.ElapsedMilliseconds,
            Data = finalCards,
            Actions = new() { BuildHotelNavAction(cityName, cityId, checkInIso, checkOutIso, rooms, adults, children) },
            QuickReplies = finalCards.Count > 0
                ? new() { "Compare top 3 hotels", "Show rooms for first hotel", "Filter free cancellation" }
                : new() { "Increase budget", "Remove location filter", "Search all star ratings" },
            SummaryForModel = finalCards.Count > 0
                ? $"Found {sorted.Count} hotels in {cityName} ({checkInIso} to {checkOutIso}, {nights} night(s))."
                : $"Found 0 hotels matching criteria in {cityName} ({checkInIso} to {checkOutIso}).",
            StructuredPayloadForModel = new
            {
                city = cityName,
                checkIn = checkInIso,
                checkOut = checkOutIso,
                nights,
                totalFound = sorted.Count,
                hotels = finalCards.Select(h => new
                {
                    h.ResultRef,
                    h.HotelName,
                    h.Location,
                    h.StarRating,
                    h.Price,
                    h.PricePerNight,
                    h.RoomCategorySummary,
                    h.MealPlan,
                    h.FreeCancellation
                })
            }
        };
    }

    private async Task<(long CityId, string CityName)> ResolveHotelCityAsync(string rawCity, CancellationToken ct)
    {
        var clean = TravelAssistantToolHelpers.CleanCityName(rawCity);
        if (string.IsNullOrWhiteSpace(clean)) return (0, string.Empty);

        try
        {
            var places = await _placesService.GetPlacesAsync(clean, "hotel", "all", null, 8, ct);
            var cityMatch = places.FirstOrDefault(p => string.Equals(p.LocationType, "CITY", StringComparison.OrdinalIgnoreCase))
                            ?? places.FirstOrDefault(p => !string.Equals(p.LocationType, "HOTEL", StringComparison.OrdinalIgnoreCase));
            if (cityMatch != null && long.TryParse(cityMatch.SearchCityId ?? cityMatch.CityId ?? cityMatch.CityCode, out var pCityId) && pCityId > 0)
            {
                return (pCityId, cityMatch.CityName);
            }
        }
        catch { /* fallback */ }

        try
        {
            var lower = clean.ToLowerInvariant();
            var dbCity = await _dbContext.HotelCities
                .AsNoTracking()
                .Where(c => c.IsActive && (c.CityName.ToLower() == lower || c.CityName.ToLower().StartsWith(lower)))
                .OrderByDescending(c => c.CityName.ToLower() == lower ? 1 : 0)
                .ThenByDescending(c => c.HotelCount)
                .FirstOrDefaultAsync(ct);

            if (dbCity != null && dbCity.CityId > 0)
            {
                return (dbCity.CityId, dbCity.CityName);
            }
        }
        catch { /* optional in isolated unit tests */ }

        return (0, clean);
    }

    private static List<RoomGuestDto> BuildRoomGuests(int rooms, int adults, int children)
    {
        rooms = Math.Clamp(rooms, 1, 4);
        adults = Math.Max(rooms, adults);
        var list = new List<RoomGuestDto>();
        int adultsPerRoom = adults / rooms;
        int extraAdults = adults % rooms;
        int childrenPerRoom = children / rooms;
        int extraChildren = children % rooms;

        for (int r = 0; r < rooms; r++)
        {
            int rAdults = adultsPerRoom + (r < extraAdults ? 1 : 0);
            int rChildren = Math.Min(4, childrenPerRoom + (r < extraChildren ? 1 : 0));
            var ages = Enumerable.Repeat(8, rChildren).ToList();
            list.Add(new RoomGuestDto
            {
                NoOfAdults = rAdults,
                NoOfChild = rChildren,
                ChildAge = ages
            });
        }
        return list;
    }

    private static string BuildHotelRoute(string city, long cityId, string checkIn, string checkOut, int rooms, int adults, int children, string? refId = null, string? selectHotelKey = null, string? selectHotelName = null)
    {
        var q = $"destination={Uri.EscapeDataString(city)}&cityId={cityId}&internalCityId={cityId}&checkInDate={checkIn}&checkOutDate={checkOut}&rooms={rooms}&adults={adults}&children={children}";
        if (!string.IsNullOrWhiteSpace(refId)) q += $"&selectionRef={Uri.EscapeDataString(refId)}";
        if (!string.IsNullOrWhiteSpace(selectHotelKey)) q += $"&selectHotel={Uri.EscapeDataString(selectHotelKey)}";
        if (!string.IsNullOrWhiteSpace(selectHotelName)) q += $"&selectHotelName={Uri.EscapeDataString(selectHotelName)}";
        return $"/search/hotels?{q}";
    }

    private static TravelAssistantActionDto BuildHotelNavAction(string city, long cityId, string checkIn, string checkOut, int rooms, int adults, int children) => new()
    {
        Type = "navigate",
        Label = $"View Hotels in {city} on PickNBook",
        Route = BuildHotelRoute(city, cityId, checkIn, checkOut, rooms, adults, children),
        Vertical = "hotel"
    };
}
