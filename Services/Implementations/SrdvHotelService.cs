using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Entities;
using PickNBook.Api.Data;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using PickNBook.Api.Helpers;

namespace PickNBook.Api.Services
{
    public partial class SrdvHotelService : IHotelService
    {
        private static readonly Dictionary<long, long> CityMasterCatalogMap = new()
        {
            // Sub/Duplicate/Other City ID -> Master City ID (SRDV Master Inventory)
            { 2924447, 2948193 }, // Mumbai (13 hotels) -> Mumbai Master (2,169 hotels)
            { 2922907, 2947514 }, // Hyderabad (1 hotel) -> Hyderabad Master (2,071 hotels)
            { 2922913, 2948216 }, // Bengaluru (1 hotel) -> Bengaluru Master (3,764 hotels)
            { 2935302, 2936442 }, // Delhi (1 hotel) -> New Delhi Master (4,962 hotels)
            { 2934215, 2946990 }, // Chennai (5 hotels) -> Chennai Master (1,866 hotels)
            { 2923061, 2947412 }, // Jaipur District (3 hotels) -> Jaipur Master (1,948 hotels)
            { 2923060, 2945966 }, // Udaipur District (1 hotel) -> Udaipur Master (1,175 hotels)
            { 2675788, 2947498 }, // Indore District (8 hotels) -> Indore Master (875 hotels)
            { 2913953, 2922899 }, // Ernakulam District (11 hotels) -> Ernakulam Master (461 hotels)
            { 2677030, 2913880 }, // Ratnagiri District (3 hotels) -> Ratnagiri (59 hotels)
            { 2675555, 2911458 }, // Shimoga District (1 hotel) -> Shimoga (43 hotels)
            { 2676797, 2867704 }, // Tinsukia District (6 hotels) -> Tinsukia (27 hotels)
            { 2677451, 2941194 }, // Daman District (4 hotels) -> Daman (71 hotels)
            { 2915213, 2915216 }, // Kasaragod District (2 hotels) -> Kasaragod (11 hotels)
        };

        private readonly HttpClient _httpClient;
        private readonly SrdvSettings _settings;
        private readonly IMemoryCache _cache;
        private readonly ILogger<SrdvHotelService>? _logger;
        private readonly IServiceProvider _serviceProvider;
        
        public SrdvHotelService(HttpClient httpClient, IOptions<SrdvSettings> settings, IMemoryCache cache, IServiceProvider serviceProvider, ILogger<SrdvHotelService>? logger = null)
        {
            _httpClient = httpClient;
            _httpClient.Timeout = TimeSpan.FromSeconds(180); // Increased from 60s to handle slow responses
            _httpClient.DefaultRequestHeaders.ExpectContinue = false;
            _settings = settings.Value;
            _cache = cache;
            _serviceProvider = serviceProvider;
            _logger = logger;

            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }
        }

        public async Task<PickNBookHotelSearchResponseDto> SearchHotelsAsync(
            string cityCode,
            DateTime checkInDate,
            DateTime checkOutDate,
            int adults = 1,
            int rooms = 1,
            int children = 0,
            int[]? childAges = null,
            string preferredHotel = "",
            int minRating = 1,
            int maxRating = 5,
            string bookingMode = "5",
            string guestNationality = "IN")
        {
            int noOfNights = Math.Max(1, (checkOutDate - checkInDate).Days);
            var req = new SrdvHotelSearchRequestDto
            {
                EndUserIp = "127.0.0.1",
                ClientId = _settings.ClientId,
                UserName = _settings.UserName,
                Password = _settings.Password,
                CheckInDate = checkInDate.ToString("yyyy-MM-dd"),
                CheckOutDate = checkOutDate.ToString("yyyy-MM-dd"),
                NoOfNights = noOfNights,
                BookingMode = string.IsNullOrWhiteSpace(bookingMode) ? "5" : bookingMode,
                CountryCode = "IN",
                CityId = long.TryParse(cityCode, out var cc) ? cc : null,
                ResultCount = "500",
                PreferredCurrency = "INR",
                GuestNationality = string.IsNullOrWhiteSpace(guestNationality) ? "IN" : guestNationality,
                NoOfRooms = Math.Max(1, rooms).ToString(),
                RoomGuests = new List<RoomGuestDto>
                {
                    new RoomGuestDto
                    {
                        NoOfAdults = Math.Max(1, adults),
                        NoOfChild = Math.Max(0, children),
                        ChildAge = childAges != null ? new List<int>(childAges) : new List<int>()
                    }
                },
                PreferredHotel = preferredHotel ?? "",
                MaxRating = maxRating.ToString(),
                MinRating = minRating.ToString(),
                ReviewScore = null,
                IsNearBySearchAllowed = false
            };

            return await SearchHotelsMultiLevelAsync(req);
        }

        public async Task<PickNBookHotelSearchResponseDto> SearchHotelsMultiLevelAsync(SrdvHotelSearchRequestDto request)
        {
            if (request.CityId.HasValue && CityMasterCatalogMap.TryGetValue(request.CityId.Value, out var masterCityId))
            {
                request.CityId = masterCityId;
            }

            var cacheKey = BuildHotelSearchCacheKey(
                request.CityId,
                request.HotelCodes,
                request.CheckInDate,
                request.NoOfNights,
                request.CheckOutDate,
                request.GuestNationality,
                request.RoomGuests,
                request.MinRating,
                request.MaxRating);

            if (_cache.TryGetValue(cacheKey, out PickNBookHotelSearchResponseDto? cachedResponse))
            {
                return cachedResponse!;
            }

            var response = await SearchHotelsMultiLevelRawAsync(request);
            
            // Only cache in main search cache if finished and valid
            if (response != null && response.ResultStatus == "COMPLETED" && (response.Error == null || response.Error.ErrorCode == 0))
            {
                _cache.Set(cacheKey, response, TimeSpan.FromMinutes(5));
            }

            return response ?? new PickNBookHotelSearchResponseDto();
        }

        private async Task<PickNBookHotelSearchResponseDto> SearchHotelsMultiLevelRawAsync(SrdvHotelSearchRequestDto request)
        {

            // Build clean supplier outbound request matching new SRDV v8 specification
            var supplierReq = new SrdvSupplierHotelSearchRequest
            {
                CheckInDate = request.CheckInDate,
                GuestNationality = string.IsNullOrWhiteSpace(request.GuestNationality) ? "IN" : request.GuestNationality.Trim().ToUpperInvariant()
            };

            // Calculate NoOfNights (1 to 30)
            if (request.NoOfNights >= 1 && request.NoOfNights <= 30)
            {
                supplierReq.NoOfNights = request.NoOfNights;
            }
            else if (DateTime.TryParse(request.CheckInDate, out var cIn) && DateTime.TryParse(request.CheckOutDate, out var cOut) && cOut > cIn)
            {
                supplierReq.NoOfNights = Math.Clamp((cOut - cIn).Days, 1, 30);
            }
            else
            {
                supplierReq.NoOfNights = 1;
            }

            // CityId (positive integer) - auto-redirect known low-inventory duplicate IDs to primary catalogue
            var resolvedCityId = request.CityId;
            if (resolvedCityId.HasValue && CityMasterCatalogMap.TryGetValue(resolvedCityId.Value, out var masterCityId))
            {
                resolvedCityId = masterCityId;
                request.CityId = masterCityId;
            }

            if (resolvedCityId.HasValue && resolvedCityId.Value > 0)
            {
                supplierReq.CityId = resolvedCityId.Value;
            }

            // HotelCodes (integer[], max 200, positive integers)
            // Spec: Send this or CityId; when both arrive HotelCodes wins.
            if (request.HotelCodes != null && request.HotelCodes.Count > 0)
            {
                supplierReq.HotelCodes = request.HotelCodes.Where(h => h > 0).Distinct().Take(200).ToList();
                if (supplierReq.HotelCodes.Count > 0)
                {
                    supplierReq.CityId = null; // When both arrive HotelCodes wins
                }
            }

            // RoomGuests (1 to 9 rooms)
            if (request.RoomGuests != null && request.RoomGuests.Count > 0)
            {
                foreach (var rg in request.RoomGuests.Take(9))
                {
                    int adults = Math.Clamp(rg.NoOfAdults, 1, 6);
                    int child = Math.Clamp(rg.NoOfChild, 0, 4);
                    List<int>? ages = null;
                    if (child > 0)
                    {
                        ages = rg.ChildAge != null ? rg.ChildAge.Take(child).Select(age => Math.Clamp(age, 0, 17)).ToList() : new List<int>();
                        while (ages.Count < child) ages.Add(5); // ChildAge count must equal NoOfChild
                    }
                    supplierReq.RoomGuests.Add(new SrdvSupplierRoomGuest
                    {
                        NoOfAdults = adults,
                        NoOfChild = child,
                        ChildAge = ages
                    });
                }
            }
            if (supplierReq.RoomGuests.Count == 0)
            {
                supplierReq.RoomGuests.Add(new SrdvSupplierRoomGuest { NoOfAdults = 1, NoOfChild = 0 });
            }

            // Ratings (0 to 7)
            if (int.TryParse(request.MinRating, out var minR)) supplierReq.MinRating = Math.Clamp(minR, 0, 7);
            if (int.TryParse(request.MaxRating, out var maxR)) supplierReq.MaxRating = Math.Clamp(maxR, 0, 7);
            if (supplierReq.MinRating.HasValue && supplierReq.MaxRating.HasValue && supplierReq.MinRating > supplierReq.MaxRating)
            {
                supplierReq.MinRating = supplierReq.MaxRating;
            }

            var cacheKey = BuildHotelSearchCacheKey(
                supplierReq.CityId,
                supplierReq.HotelCodes,
                supplierReq.CheckInDate,
                supplierReq.NoOfNights,
                null,
                supplierReq.GuestNationality,
                request.RoomGuests,
                supplierReq.MinRating?.ToString(),
                supplierReq.MaxRating?.ToString());
            if (_cache.TryGetValue(cacheKey, out PickNBookHotelSearchResponseDto? cachedDto) && cachedDto != null)
            {
                return cachedDto;
            }

            try
            {
                var searchUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/Search";
                var outboundJson = JsonSerializer.Serialize(supplierReq, new JsonSerializerOptions { WriteIndented = true });
                _logger?.LogDebug("[SUPPLIER-DEBUG] Outbound request to {Url}:\n{Payload}", searchUrl, PickNBook.Api.Infrastructure.Logging.DataMaskingHelper.MaskPayload(outboundJson, 4000));

                var response = await SendSrdvHotelPostAsync(searchUrl, supplierReq);
                response.EnsureSuccessStatusCode();

                // Streaming deserialization
                using var stream = await response.Content.ReadAsStreamAsync();
                var serializerOptions = new JsonSerializerOptions 
                { 
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = JsonNumberHandling.AllowReadingFromString 
                };
                serializerOptions.Converters.Add(new PickNBook.Api.Models.DTOs.SafeListConverterFactory());
                
                var srdvResponse = await JsonSerializer.DeserializeAsync<SrdvRawHotelSearchResponse>(stream, serializerOptions);

                if (srdvResponse == null)
                    return new PickNBookHotelSearchResponseDto();

                var responseDto = new PickNBookHotelSearchResponseDto
                {
                    SrdvType = srdvResponse.SrdvType,
                    CityId = string.IsNullOrEmpty(srdvResponse.CityId) ? (request.CityId?.ToString() ?? string.Empty) : srdvResponse.CityId,
                    Remarks = srdvResponse.Remarks,
                    CheckInDate = string.IsNullOrEmpty(srdvResponse.CheckInDate) ? request.CheckInDate : srdvResponse.CheckInDate,
                    CheckOutDate = string.IsNullOrEmpty(srdvResponse.CheckOutDate) ? request.CheckOutDate : srdvResponse.CheckOutDate,
                    PreferredCurrency = srdvResponse.PreferredCurrency,
                    TraceId = long.TryParse(srdvResponse.TraceId, out var tid) ? tid : (srdvResponse.TraceId != null ? srdvResponse.TraceId.GetHashCode() : 0),
                    ResultStatus = string.IsNullOrWhiteSpace(srdvResponse.ResultStatus) ? "COMPLETED" : srdvResponse.ResultStatus,
                    RecheckAfterMs = srdvResponse.RecheckAfterMs,
                    RecheckTimeoutSeconds = srdvResponse.RecheckTimeoutSeconds,
                    ApiTimeMs = srdvResponse.ApiTimeMs
                };

                if (srdvResponse.Error != null)
                {
                    responseDto.Error.ErrorCode = srdvResponse.Error.ErrorCode;
                    responseDto.Error.ErrorMessage = srdvResponse.Error.ErrorMessage;
                    if (srdvResponse.Error.ErrorCode != 0)
                    {
                        _logger?.LogWarning("SRDV Hotel Search API returned supplier error ({ErrorCode}): {ErrorMessage}", srdvResponse.Error.ErrorCode, srdvResponse.Error.ErrorMessage);
                        if (string.IsNullOrWhiteSpace(responseDto.Error.ErrorMessage))
                        {
                            responseDto.Error.ErrorMessage = srdvResponse.Error.ErrorCode switch
                            {
                                7201 => "Suggested location/hotel ID has expired (older than 30 days). Please refresh suggestions.",
                                13000 => "HotelCodes mode is not supported on CityAutoSuggest accounts.",
                                _ => responseDto.Error.ErrorMessage
                            };
                        }
                    }
                }

                if (srdvResponse.NoOfRooms != null)
                {
                    foreach (var nr in srdvResponse.NoOfRooms)
                    {
                        var nrDto = new HotelSearchNoOfRoomsDto
                        {
                            NoOfAdults = nr.NoOfAdults,
                            NoOfChild = nr.NoOfChild
                        };
                        if (nr.ChildAge != null)
                        {
                            foreach (var c in nr.ChildAge)
                            {
                                if (c.ValueKind == JsonValueKind.Number) nrDto.ChildAge.Add(c.GetInt32());
                            }
                        }
                        responseDto.NoOfRooms.Add(nrDto);
                    }
                }
                else
                {
                    foreach (var rg in request.RoomGuests)
                    {
                        responseDto.NoOfRooms.Add(new HotelSearchNoOfRoomsDto { NoOfAdults = rg.NoOfAdults.ToString(), NoOfChild = rg.NoOfChild.ToString(), ChildAge = new List<int>(rg.ChildAge ?? new List<int>()) });
                    }
                }

                using var markupScope = _serviceProvider.CreateScope();
                var markupService = markupScope.ServiceProvider.GetService<IHotelMarkupService>();
                var activeRules = markupService != null ? await markupService.GetActiveRulesAsync() : null;

                if (srdvResponse.Results != null)
                {
                    long? resolvedSearchTraceId = responseDto.TraceId is long tidVal && tidVal > 0
                        ? tidVal
                        : (long.TryParse(responseDto.TraceId?.ToString(), out var parsedTrace) && parsedTrace > 0 ? parsedTrace : null);

                    foreach (var hotel in srdvResponse.Results)
                    {
                        var item = MapRawHotelToResultItem(hotel);
                        item.TraceId = resolvedSearchTraceId;

                        // Calculate & Apply Hotel Markup synchronously in memory (<5ms for all hotels)
                        try
                        {
                            if (markupService != null && item.Price != null)
                            {
                                ApplyMarkupAndGst(markupService, activeRules, item.Price, request.CityId?.ToString(), item.HotelCode, "B2C");
                                item.OfferedFare = item.Price.OfferedPrice;
                            }
                        }
                        catch (Exception mkEx)
                        {
                            _logger?.LogWarning(mkEx, "Failed to apply hotel search markup for HotelCode {HotelCode}", item.HotelCode);
                        }

                        var offerDto = MapToOfferDto(item, responseDto, request);
                        offerDto.Price = item.OfferedFare;
                        _cache.Set(item.HotelCode, offerDto, TimeSpan.FromMinutes(30));
                        _cache.Set(item.ResultIndex, offerDto, TimeSpan.FromMinutes(30));

                        responseDto.Results.Add(item);
                    }
                }

                // Cache initial wave by TraceId
                if (responseDto.TraceId != null)
                {
                    _cache.Set($"HotelSearch_Trace_{responseDto.TraceId}", responseDto, TimeSpan.FromMinutes(20));
                }

                // Server-side fast-poll if PARTIAL (up to 5 seconds)
                if (responseDto.ResultStatus == "PARTIAL" && long.TryParse(responseDto.TraceId?.ToString(), out var traceIdNum) && traceIdNum > 0)
                {
                    _logger?.LogInformation("[SRDV-HOTEL] Search returned PARTIAL for TraceId {TraceId}. Fast-polling RecheckSearch...", traceIdNum);
                    var pollStart = DateTime.UtcNow;
                    var maxPollDuration = TimeSpan.FromSeconds(5);
                    int delayMs = Math.Clamp(responseDto.RecheckAfterMs > 0 ? responseDto.RecheckAfterMs : 1000, 500, 3000);

                    while (responseDto.ResultStatus == "PARTIAL" && (DateTime.UtcNow - pollStart) < maxPollDuration)
                    {
                        await Task.Delay(delayMs);
                        var polled = await RecheckSearchAsync(traceIdNum);
                        if (polled != null && (polled.Error == null || polled.Error.ErrorCode == 0))
                        {
                            responseDto = polled;
                            if (responseDto.ResultStatus == "COMPLETED")
                            {
                                _logger?.LogInformation("[SRDV-HOTEL] Fast-poll COMPLETED for TraceId {TraceId} in {ElapsedMs}ms", traceIdNum, (DateTime.UtcNow - pollStart).TotalMilliseconds);
                                break;
                            }
                            delayMs = Math.Clamp(responseDto.RecheckAfterMs > 0 ? responseDto.RecheckAfterMs : 1000, 500, 3000);
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                if (responseDto != null && responseDto.ResultStatus == "COMPLETED" && responseDto.Error.ErrorCode == 0 && responseDto.Results != null && responseDto.Results.Count > 0)
                {
                    _cache.Set(cacheKey, responseDto, TimeSpan.FromMinutes(5));
                }

                return responseDto;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "SRDV API unreachable or error occurred during SearchHotels: {Error}", ex.Message);
                return new PickNBookHotelSearchResponseDto();
            }
        }

        public async Task<PickNBookHotelSearchResponseDto> RecheckSearchAsync(long traceId)
        {
            if (traceId <= 0)
            {
                return new PickNBookHotelSearchResponseDto
                {
                    Error = new HotelSearchErrorDto { ErrorCode = 1, ErrorMessage = "Invalid TraceId" }
                };
            }

            var recheckReq = new SrdvHotelRecheckRequestDto { TraceId = traceId };
            var recheckUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/RecheckSearch";

            try
            {
                var outboundJson = JsonSerializer.Serialize(recheckReq);
                _logger?.LogDebug("[SUPPLIER-DEBUG] Outbound RecheckSearch to {Url}:\n{Payload}", recheckUrl, PickNBook.Api.Infrastructure.Logging.DataMaskingHelper.MaskPayload(outboundJson, 4000));

                var response = await SendSrdvHotelPostAsync(recheckUrl, recheckReq);
                response.EnsureSuccessStatusCode();

                using var stream = await response.Content.ReadAsStreamAsync();
                var serializerOptions = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = JsonNumberHandling.AllowReadingFromString
                };
                serializerOptions.Converters.Add(new PickNBook.Api.Models.DTOs.SafeListConverterFactory());

                var srdvResponse = await JsonSerializer.DeserializeAsync<SrdvRawHotelSearchResponse>(stream, serializerOptions);
                if (srdvResponse == null)
                {
                    return new PickNBookHotelSearchResponseDto();
                }

                // Check for cached initial wave rows
                _cache.TryGetValue($"HotelSearch_Trace_{traceId}", out PickNBookHotelSearchResponseDto? cachedWave);

                var responseDto = cachedWave ?? new PickNBookHotelSearchResponseDto();
                responseDto.TraceId = traceId;
                responseDto.ResultStatus = string.IsNullOrWhiteSpace(srdvResponse.ResultStatus) ? "COMPLETED" : srdvResponse.ResultStatus;
                responseDto.RecheckAfterMs = srdvResponse.RecheckAfterMs;
                responseDto.RecheckTimeoutSeconds = srdvResponse.RecheckTimeoutSeconds;
                responseDto.ApiTimeMs = srdvResponse.ApiTimeMs;

                if (srdvResponse.Error != null)
                {
                    responseDto.Error.ErrorCode = srdvResponse.Error.ErrorCode;
                    responseDto.Error.ErrorMessage = srdvResponse.Error.ErrorMessage;
                    if (srdvResponse.Error.ErrorCode != 0)
                    {
                        _logger?.LogWarning("SRDV RecheckSearch API returned error ({ErrorCode}): {ErrorMessage}", srdvResponse.Error.ErrorCode, srdvResponse.Error.ErrorMessage);
                        return responseDto;
                    }
                }

                // Per SRDV Docs: While still running, Results array is empty. Keep the rows you already have!
                if (srdvResponse.Results != null && srdvResponse.Results.Count > 0)
                {
                    using var markupScope = _serviceProvider.CreateScope();
                    var markupService = markupScope.ServiceProvider.GetService<IHotelMarkupService>();
                    var activeRules = markupService != null ? await markupService.GetActiveRulesAsync() : null;

                    var resultMap = new Dictionary<string, HotelSearchResultItemDto>(StringComparer.OrdinalIgnoreCase);
                    if (cachedWave?.Results != null)
                    {
                        foreach (var existing in cachedWave.Results)
                        {
                            if (!string.IsNullOrEmpty(existing.HotelCode))
                            {
                                resultMap[existing.HotelCode] = existing;
                            }
                        }
                    }

                    foreach (var hotel in srdvResponse.Results)
                    {
                        var item = MapRawHotelToResultItem(hotel);
                        item.TraceId = traceId;

                        if (markupService != null && item.Price != null)
                        {
                            try
                            {
                                ApplyMarkupAndGst(markupService, activeRules, item.Price, responseDto.CityId, item.HotelCode, "B2C");
                                item.OfferedFare = item.Price.OfferedPrice;
                            }
                            catch (Exception mkEx)
                            {
                                _logger?.LogWarning(mkEx, "Failed to apply hotel search markup for HotelCode {HotelCode}", item.HotelCode);
                            }
                        }

                        var offerDto = new HotelOfferDto
                        {
                            OfferId = item.ResultIndex,
                            HotelId = item.HotelCode,
                            HotelName = item.HotelName,
                            CityCode = responseDto.CityId,
                            Latitude = double.TryParse(item.Latitude, out var ltVal) ? ltVal : null,
                            Longitude = double.TryParse(item.Longitude, out var lgVal) ? lgVal : null,
                            Address = item.HotelAddress,
                            CheckInDate = responseDto.CheckInDate,
                            CheckOutDate = responseDto.CheckOutDate,
                            RoomQuantity = responseDto.NoOfRooms.Count > 0 ? responseDto.NoOfRooms.Count : 1,
                            AdultQuantity = responseDto.NoOfRooms.Count > 0 && int.TryParse(responseDto.NoOfRooms[0].NoOfAdults, out var aq) ? aq : 1,
                            ChildQuantity = responseDto.NoOfRooms.Count > 0 && int.TryParse(responseDto.NoOfRooms[0].NoOfChild, out var cq) ? cq : 0,
                            Price = item.OfferedFare,
                            Currency = item.Price?.CurrencyCode ?? "INR",
                            SrdvIndex = int.TryParse(item.SrdvIndex, out var siVal) ? siVal : 0,
                            TraceId = traceId.ToString(),
                            ResultIndex = item.ResultIndex
                        };

                        _cache.Set(item.HotelCode, offerDto, TimeSpan.FromMinutes(30));
                        _cache.Set(item.ResultIndex, offerDto, TimeSpan.FromMinutes(30));

                        if (!string.IsNullOrEmpty(item.HotelCode))
                        {
                            resultMap[item.HotelCode] = item;
                        }
                    }

                    responseDto.Results = resultMap.Values.ToList();
                }

                // Update cache under TraceId
                _cache.Set($"HotelSearch_Trace_{traceId}", responseDto, TimeSpan.FromMinutes(20));
                return responseDto;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "SRDV API unreachable or error occurred during RecheckSearch for TraceId {TraceId}: {Error}", traceId, ex.Message);
                if (_cache.TryGetValue($"HotelSearch_Trace_{traceId}", out PickNBookHotelSearchResponseDto? cachedFallback))
                {
                    return cachedFallback;
                }
                return new PickNBookHotelSearchResponseDto
                {
                    TraceId = traceId,
                    Error = new HotelSearchErrorDto { ErrorCode = 500, ErrorMessage = ex.Message }
                };
            }
        }

        private static HotelSearchResultItemDto MapRawHotelToResultItem(SrdvRawHotelResult hotel)
        {
            var item = new HotelSearchResultItemDto
            {
                SrdvIndex = hotel.SrdvIndex,
                ResultIndex = hotel.ResultIndex,
                OfferedFare = hotel.OfferedFare,
                HotelCode = hotel.HotelCode,
                HotelName = hotel.HotelName,
                HotelCategory = hotel.HotelCategory,
                StarRating = hotel.StarRating,
                HotelDescription = hotel.HotelDescription,
                HotelPromotion = hotel.HotelPromotion,
                HotelPolicy = hotel.HotelPolicy,
                HotelPicture = hotel.HotelPicture,
                HotelAddress = hotel.HotelAddress,
                City = hotel.City,
                State = hotel.State,
                PinCode = hotel.PinCode,
                Country = hotel.Country,
                HotelContactNo = hotel.HotelContactNo,
                HotelMap = hotel.HotelMap,
                Latitude = hotel.Latitude,
                Longitude = hotel.Longitude,
                HotelLocation = hotel.HotelLocation,
                SupplierPrice = hotel.SupplierPrice
            };

            if (hotel.Facilities != null)
            {
                foreach (var fac in hotel.Facilities)
                {
                    var facItem = new HotelSearchFacilityItemDto { RoomPrice = fac.RoomPrice };
                    if (fac.FacilitiesNames != null)
                    {
                        foreach (var fn in fac.FacilitiesNames)
                        {
                            if (fn.ValueKind == JsonValueKind.String) facItem.FacilitiesNames.Add(fn.GetString() ?? "");
                        }
                    }
                    item.Facilities.Add(facItem);
                }
            }

            if (hotel.Rooms != null)
            {
                foreach (var rm in hotel.Rooms)
                {
                    item.Rooms.Add(new HotelSearchRoomCategoryDto { Cateogry = string.IsNullOrEmpty(rm.Category) ? rm.Cateogry : rm.Category });
                }
            }

            var rawPrice = hotel.Price;
            if (rawPrice != null)
            {
                item.Price = new HotelSearchPriceDto
                {
                    CurrencyCode = rawPrice.CurrencyCode,
                    RoomPrice = rawPrice.RoomPrice,
                    Tax = rawPrice.Tax,
                    ExtraGuestCharge = rawPrice.ExtraGuestCharge,
                    ChildCharge = rawPrice.ChildCharge,
                    OtherCharges = rawPrice.OtherCharges,
                    Discount = rawPrice.Discount,
                    PublishedPrice = rawPrice.PublishedPrice,
                    PublishedPriceRoundedOff = rawPrice.PublishedPriceRoundedOff,
                    OfferedPrice = rawPrice.OfferedPrice,
                    OfferedPriceRoundedOff = rawPrice.OfferedPriceRoundedOff,
                    ServiceTax = rawPrice.ServiceTax,
                    TDS = rawPrice.TDS,
                    ServiceCharge = rawPrice.ServiceCharge,
                    TotalGSTAmount = rawPrice.TotalGSTAmount,
                    B2CTotalPrice = rawPrice.OfferedPrice,
                    B2CBasePrice = Math.Max(0m, rawPrice.OfferedPrice - rawPrice.TotalGSTAmount)
                };

                if (rawPrice.GST != null)
                {
                    item.Price.GST = new HotelSearchGstDto
                    {
                        CGSTAmount = rawPrice.GST.CGSTAmount,
                        CGSTRate = rawPrice.GST.CGSTRate,
                        CessAmount = rawPrice.GST.CessAmount,
                        CessRate = rawPrice.GST.CessRate,
                        IGSTAmount = rawPrice.GST.IGSTAmount,
                        IGSTRate = rawPrice.GST.IGSTRate,
                        SGSTAmount = rawPrice.GST.SGSTAmount,
                        SGSTRate = rawPrice.GST.SGSTRate,
                        TaxableAmount = rawPrice.GST.TaxableAmount
                    };
                }
            }

            return item;
        }

        private static HotelOfferDto MapToOfferDto(HotelSearchResultItemDto item, PickNBookHotelSearchResponseDto responseDto, SrdvHotelSearchRequestDto request)
        {
            return new HotelOfferDto
            {
                OfferId = item.ResultIndex,
                HotelId = item.HotelCode,
                HotelName = item.HotelName,
                CityCode = request.CityId?.ToString() ?? string.Empty,
                Latitude = double.TryParse(item.Latitude, out var ltVal) ? ltVal : null,
                Longitude = double.TryParse(item.Longitude, out var lgVal) ? lgVal : null,
                Address = item.HotelAddress,
                CheckInDate = request.CheckInDate,
                CheckOutDate = request.CheckOutDate,
                RoomQuantity = int.TryParse(request.NoOfRooms, out var rmQty) ? rmQty : 1,
                AdultQuantity = request.RoomGuests != null && request.RoomGuests.Count > 0 ? request.RoomGuests[0].NoOfAdults : 1,
                ChildQuantity = request.RoomGuests != null && request.RoomGuests.Count > 0 ? request.RoomGuests[0].NoOfChild : 0,
                Price = item.OfferedFare,
                Currency = item.Price?.CurrencyCode ?? "INR",
                SrdvIndex = int.TryParse(item.SrdvIndex, out var siVal) ? siVal : 0,
                TraceId = responseDto.TraceId?.ToString(),
                ResultIndex = item.ResultIndex
            };
        }

        public async Task<HotelOfferDto?> GetOfferDetailsAsync(string offerId)
        {
            if (string.IsNullOrEmpty(offerId)) return null;

            if (_logger != null) _logger.LogDebug("GetOfferDetailsAsync invoked with offerId: '{OfferId}'", offerId);

            if (offerId.StartsWith("offer-"))
            {
                offerId = offerId.Substring(6);
            }
            
            if (_cache.TryGetValue(offerId, out HotelOfferDto? offer))
            {
                if (_logger != null) _logger.LogDebug("Found EXACT match in cache for '{OfferId}'", offerId);
                return await Task.FromResult(offer);
            }

            // Fallback for composite OfferId: TraceId_ResultIndex_HotelCode...
            var parts = offerId.Split('_');
            foreach (var part in parts)
            {
                // Remove trailing -roomIndex if it exists to match the cache key
                var cleanPart = part;
                if (cleanPart.Contains("-") && cleanPart.LastIndexOf('-') > 0)
                {
                    var possibleIdx = cleanPart.Substring(cleanPart.LastIndexOf('-') + 1);
                    if (int.TryParse(possibleIdx, out _))
                    {
                        cleanPart = cleanPart.Substring(0, cleanPart.LastIndexOf('-'));
                    }
                }

                if (_logger != null) _logger.LogDebug("Checking cache for part: '{Part}' and cleanPart: '{CleanPart}'", part, cleanPart);

                if (!string.IsNullOrEmpty(cleanPart) && _cache.TryGetValue(cleanPart, out HotelOfferDto? fallbackOffer))
                {
                    if (_logger != null) _logger.LogDebug("Found match for cleanPart: '{CleanPart}'", cleanPart);
                    return await Task.FromResult(fallbackOffer);
                }
                if (!string.IsNullOrEmpty(part) && _cache.TryGetValue(part, out HotelOfferDto? fallbackOfferExact))
                {
                    if (_logger != null) _logger.LogDebug("Found match for part: '{Part}'", part);
                    return await Task.FromResult(fallbackOfferExact);
                }
            }

            if (_logger != null) _logger.LogDebug("No match found in cache for any part of '{OfferId}'", offerId);
            return null;
        }

        public async Task<HotelBookingResponseDto> BookHotelAsync(
            string offerId,
            string guestName,
            string guestEmail,
            string guestPhone,
            string userId)
        {
            var offer = await GetOfferDetailsAsync(offerId);
            if (offer == null || string.IsNullOrEmpty(offer.TraceId) || string.IsNullOrEmpty(offer.ResultIndex))
                throw new Exception("Invalid or expired offer.");

            PickNBookBlockRoomResponseDto? blockResponse = null;
            if (_cache.TryGetValue($"block_{offer.ResultIndex}", out PickNBookBlockRoomResponseDto? cachedBlock) && cachedBlock != null)
            {
                _logger?.LogInformation("Found BlockRoomResult in cache for ResultIndex {ResultIndex}", offer.ResultIndex);
                blockResponse = cachedBlock;
            }
            else
            {
                long.TryParse(offer.TraceId, out var otid);
                var blockReq = new BlockRoomRequestDto
                {
                    TraceId = otid,
                    ResultIndex = offer.ResultIndex ?? "",
                    RoomIndex = "1",
                    HotelCode = offer.HotelCode,
                    HotelName = offer.HotelName,
                    NoOfRooms = offer.RoomQuantity,
                    Price = offer.Price
                };
                blockResponse = await BlockRoomAsync(blockReq);
            }
            var blockResult = blockResponse?.BlockRoomResult;

            var nameParts = guestName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            string firstName = nameParts.Length > 0 ? nameParts[0] : "Guest";
            string lastName  = nameParts.Length > 1 ? nameParts[1] : "User";

            var passenger = new
            {
                Title = "Mr", FirstName = firstName, MiddleName = (string?)null, LastName = lastName,
                Phoneno = guestPhone, Email = guestEmail, PaxType = "1", LeadPassenger = true,
                PassportNo = (string?)null, PassportIssueDate = (string?)null, PassportExpDate = (string?)null,
                PAN = (string?)null, GSTCompanyAddress = "", GSTCompanyContactNumber = "",
                GSTCompanyName = "", GSTNumber = "", GSTCompanyEmail = ""
            };

            List<object> hotelRoomsDetails;
            if (blockResult?.HotelRoomsDetails != null && blockResult.HotelRoomsDetails.Count > 0)
            {
                hotelRoomsDetails = blockResult.HotelRoomsDetails.Select(room => (object)new
                {
                    ChildCount = room.ChildCount, RequireAllPaxDetails = room.RequireAllPaxDetails,
                    RoomId = room.RoomId, RoomStatus = room.RoomStatus, RoomIndex = room.RoomIndex,
                    RoomTypeCode = room.RoomTypeCode, RoomTypeName = room.RoomTypeName,
                    RatePlan = room.RatePlan, RatePlanCode = room.RatePlanCode,
                    InfoSource = room.InfoSource, SequenceNo = room.SequenceNo,
                    DayRates = room.DayRates.Select(d => new { d.Amount, d.Date }).ToList(),
                    SupplierPrice = room.SupplierPrice,
                    Price = new
                    {
                        CurrencyCode = room.Price.CurrencyCode, RoomPrice = room.Price.RoomPrice,
                        Tax = room.Price.Tax, ExtraGuestCharge = room.Price.ExtraGuestCharge,
                        ChildCharge = room.Price.ChildCharge, OtherCharges = room.Price.OtherCharges,
                        Discount = room.Price.Discount, PublishedPrice = room.Price.PublishedPrice,
                        PublishedPriceRoundedOff = room.Price.PublishedPriceRoundedOff,
                        OfferedPrice = room.Price.OfferedPrice, OfferedPriceRoundedOff = room.Price.OfferedPriceRoundedOff,
                        AgentCommission = room.Price.AgentCommission, AgentMarkUp = room.Price.AgentMarkUp,
                        ServiceTax = room.Price.ServiceTax, TDS = room.Price.TDS,
                        ServiceCharge = room.Price.ServiceCharge, TotalGSTAmount = room.Price.TotalGSTAmount,
                        GST = new
                        {
                            CGSTAmount = room.Price.GST.CGSTAmount, CGSTRate = room.Price.GST.CGSTRate,
                            CessAmount = room.Price.GST.CessAmount, CessRate = room.Price.GST.CessRate,
                            IGSTAmount = room.Price.GST.IGSTAmount, IGSTRate = room.Price.GST.IGSTRate,
                            SGSTAmount = room.Price.GST.SGSTAmount, SGSTRate = room.Price.GST.SGSTRate,
                            TaxableAmount = room.Price.GST.TaxableAmount
                        }
                    },
                    HotelPassenger = new[] { passenger },
                    RoomPromotion = room.RoomPromotion,
                    Amenities = room.Amenities.Select(a => new { a.Name, a.FontAwesome, a.IcoFont }).ToList(),
                    SmokingPreference = room.SmokingPreference, BedTypes = room.BedTypes,
                    HotelSupplements = room.HotelSupplements, LastCancellationDate = room.LastCancellationDate,
                    CancellationPolicies = room.CancellationPolicies.Select(cp => new
                    { cp.Charge, cp.ChargeType, cp.Currency, cp.FromDate, cp.ToDate }).ToList(),
                    BedTypeCode = (string?)null, Supplements = (string?)null
                }).ToList();
            }
            else
            {
                throw new Exception("BlockRoom data is required before booking. Please call BlockRoom first.");
            }

            var bookPayload = new
            {
                EndUserIp = "127.0.0.1",
                ClientId = _settings.ClientId,
                UserName = _settings.UserName,
                Password = _settings.Password,
                TokenId = "",
                TraceId = int.TryParse(offer.TraceId, out var tid) ? (object)tid : offer.TraceId,
                SrdvType = "MixAPI",
                SrdvIndex = offer.SrdvIndex > 0 ? offer.SrdvIndex.ToString() : "",
                ResultIndex = offer.ResultIndex,
                HotelCode = offer.HotelCode,
                HotelName = offer.HotelName,
                GuestNationality = "IN",
                NoOfRooms = (offer.RoomQuantity > 0 ? offer.RoomQuantity : 1).ToString(),
                ClientReferenceNo = 0,
                IsVoucherBooking = true,
                HotelRoomsDetails = hotelRoomsDetails
            };

            _logger?.LogInformation("Calling SRDV /Book HotelCode: {HotelCode}, TraceId: {TraceId}", offer.HotelCode, offer.TraceId);


            PickNBookBookRoomResponseDto bookRes;
            try
            {
                var httpRes = await _httpClient.PostAsJsonAsync($"{_settings.HotelBaseUrl}/Book", bookPayload);
                var contentStr = await httpRes.Content.ReadAsStringAsync();
                _logger?.LogInformation("SRDV /Book HTTP {Status}: {Preview}", httpRes.StatusCode,
                    contentStr.Length > 300 ? contentStr.Substring(0, 300) : contentStr);

                if (!httpRes.IsSuccessStatusCode)
                {
                    _logger?.LogWarning("SRDV /Book HTTP {Status}. Failing request.", httpRes.StatusCode);
                    throw new Exception($"SRDV Provider returned HTTP {httpRes.StatusCode} during Book");
                }
                else
                {
                    using var jsonDoc = JsonDocument.Parse(contentStr);
                    var root = jsonDoc.RootElement;
                    var responseDto = new PickNBookBookRoomResponseDto();
                    var resDto = responseDto.BookResult;
                    var target = root.TryGetProperty("BookResult", out var brProp) && brProp.ValueKind == JsonValueKind.Object ? brProp : root;

                    if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                    {
                        if (errProp.TryGetProperty("ErrorCode", out var ec))
                        {
                            if (ec.ValueKind == JsonValueKind.Number) 
                                resDto.Error.ErrorCode = ec.GetInt32();
                            else if (ec.ValueKind == JsonValueKind.String && int.TryParse(ec.GetString(), out int parsedCode)) 
                                resDto.Error.ErrorCode = parsedCode;
                        }
                        if (errProp.TryGetProperty("ErrorMessage", out var em)) resDto.Error.ErrorMessage = em.GetString() ?? "";
                    }
                    if (resDto.Error.ErrorCode != 0 || !string.IsNullOrEmpty(resDto.Error.ErrorMessage))
                    {
                        _logger?.LogWarning("SRDV API Book returned error: {ErrorCode} - {ErrorMessage}", resDto.Error.ErrorCode, resDto.Error.ErrorMessage);
                        bookRes = responseDto;
                    }
                    else
                    {
                        if (target.TryGetProperty("VoucherStatus", out var vs)) resDto.VoucherStatus = vs.ValueKind == JsonValueKind.True;
                        if (target.TryGetProperty("ResponseStatus", out var rs) && rs.ValueKind == JsonValueKind.Number) resDto.ResponseStatus = rs.GetInt32();
                        if (target.TryGetProperty("TraceId", out var ti))
                        {
                            if (ti.ValueKind == JsonValueKind.Number) resDto.TraceId = ti.GetInt64();
                            else if (ti.ValueKind == JsonValueKind.String && long.TryParse(ti.GetString(), out var ptid)) resDto.TraceId = ptid;
                        }
                        int stVal = resDto.ResponseStatus == 3 ? 3 : (resDto.Error.ErrorCode == 0 ? 1 : 0);
                        if (target.TryGetProperty("Status", out var st))
                        {
                            if (st.ValueKind == JsonValueKind.Number) stVal = st.GetInt32();
                            else if (st.ValueKind == JsonValueKind.String)
                            {
                                var s = st.GetString();
                                if (string.Equals(s, "Confirmed", StringComparison.OrdinalIgnoreCase)) stVal = 1;
                                else if (string.Equals(s, "Pending", StringComparison.OrdinalIgnoreCase)) stVal = 3;
                                else if (string.Equals(s, "BookFailed", StringComparison.OrdinalIgnoreCase)) stVal = 0;
                                else if (int.TryParse(s, out var ps)) stVal = ps;
                            }
                        }
                        resDto.Status = stVal;
                        if (target.TryGetProperty("HotelBookingStatus", out var hbs)) resDto.HotelBookingStatus = hbs.GetString() ?? (stVal == 1 ? "Confirmed" : (stVal == 3 ? "Pending" : "BookFailed"));
                        if (target.TryGetProperty("InvoiceNumber", out var inv)) resDto.InvoiceNumber = inv.GetString() ?? "";
                        if (target.TryGetProperty("ConfirmationNo", out var cno)) resDto.ConfirmationNo = cno.GetString() ?? "";
                        if (target.TryGetProperty("BookingRefNo", out var brn)) resDto.BookingRefNo = brn.GetString() ?? "";
                        if (target.TryGetProperty("BookingId", out var bid) && bid.ValueKind == JsonValueKind.Number) resDto.BookingId = bid.GetInt32();
                        if (target.TryGetProperty("IsPriceChanged", out var ipc)) resDto.IsPriceChanged = ipc.ValueKind == JsonValueKind.True;
                        if (target.TryGetProperty("IsCancellationPolicyChanged", out var icpc)) resDto.IsCancellationPolicyChanged = icpc.ValueKind == JsonValueKind.True;
                        if (target.TryGetProperty("SupplierBookingStatus", out var sbs)) resDto.SupplierBookingStatus = sbs.GetString() ?? "";
                        bookRes = responseDto;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Exception calling SRDV /Book.");
                throw;
            }

            var res = bookRes.BookResult;
            var confirmationNo = !string.IsNullOrEmpty(res.ConfirmationNo) ? res.ConfirmationNo
                               : !string.IsNullOrEmpty(res.BookingRefNo) ? res.BookingRefNo
                               : "";

            var finalStatus = "Confirmed";
            if (res.IsPriceChanged || res.IsCancellationPolicyChanged)
            {
                finalStatus = "VerifyPrice";
            }
            else if (!string.IsNullOrEmpty(res.HotelBookingStatus))
            {
                finalStatus = res.HotelBookingStatus;
            }
            else if (res.Status == 3)
            {
                finalStatus = "Pending";
            }
            else if (res.Status == 0)
            {
                finalStatus = "Failed";
            }

            return new HotelBookingResponseDto
            {
                BookingId = res.BookingId > 0 ? res.BookingId.ToString() : "0",
                BookingReference = confirmationNo,
                ProviderBookingId = res.BookingId.ToString(),
                HotelId = offer.HotelCode!, HotelName = offer.HotelName,
                OfferId = offerId, UserId = userId,
                GuestName = guestName, GuestEmail = guestEmail, GuestPhone = guestPhone,
                CheckInDate = offer.CheckInDate, CheckOutDate = offer.CheckOutDate,
                Adults = 1, Rooms = offer.RoomQuantity,
                Price = offer.Price, NetPrice = offer.Price, Amount = offer.Price, TotalPrice = offer.Price,
                Currency = "INR",
                Status = finalStatus,
                Error = !string.IsNullOrEmpty(res.Error?.ErrorMessage) ? res.Error.ErrorMessage : (res.Error?.ErrorCode != 0 ? $"Error Code: {res.Error?.ErrorCode}" : null),
                CreatedAt = DateTime.UtcNow
            };
        }

        public async Task<bool> CancelBookingAsync(HotelReservation reservation, string endUserIp)
        {
            int bookingIdVal = 0;
            int.TryParse(reservation.ProviderBookingId, out bookingIdVal);
            var req = new HotelCancelRequestDto
            {
                BookingId = bookingIdVal,
                TraceId = reservation.TraceId,
                Remarks = "Cancellation requested by client",
                RequestType = 4, BookingMode = 5, 
                SrdvType = reservation.SrdvType ?? string.Empty, 
                SrdvIndex = reservation.SrdvIndex ?? string.Empty,
                EndUserIp = endUserIp,
            };
            var resDto = await CancelRoomAsync(req);
            return resDto.ResponseStatus == 1;
        }

        public async Task<PickNBookBalanceResponseDto> GetApiBalanceAsync(string endUserIp)
        {
            var requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{_settings.HotelBaseUrl.TrimEnd('/')}/Balance")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                requestMessage.Headers.TryAddWithoutValidation("Api-Token", _settings.ApiToken);
            }

            var response = await _httpClient.SendAsync(requestMessage);
            response.EnsureSuccessStatusCode();

            using var contentStream = await response.Content.ReadAsStreamAsync();
            using var json = await JsonDocument.ParseAsync(contentStream);
            
            var root = json.RootElement;
            var balanceDto = new PickNBookBalanceResponseDto();
            
            if (root.TryGetProperty("Balance", out var balanceProp))
            {
                if (balanceProp.ValueKind == JsonValueKind.Number)
                    balanceDto.Balance = balanceProp.GetDecimal();
                else if (balanceProp.ValueKind == JsonValueKind.String && decimal.TryParse(balanceProp.GetString(), out var val))
                    balanceDto.Balance = val;
            }
            
            if (root.TryGetProperty("CreditLimit", out var creditProp))
            {
                if (creditProp.ValueKind == JsonValueKind.Number)
                    balanceDto.CreditLimit = creditProp.GetDecimal();
                else if (creditProp.ValueKind == JsonValueKind.String && decimal.TryParse(creditProp.GetString(), out var val))
                    balanceDto.CreditLimit = val;
            }

            if (root.TryGetProperty("HeldAmount", out var heldProp))
            {
                if (heldProp.ValueKind == JsonValueKind.Number)
                    balanceDto.HeldAmount = heldProp.GetDecimal();
                else if (heldProp.ValueKind == JsonValueKind.String && decimal.TryParse(heldProp.GetString(), out var val))
                    balanceDto.HeldAmount = val;
            }

            if (root.TryGetProperty("AvailableBalance", out var availProp))
            {
                if (availProp.ValueKind == JsonValueKind.Number)
                    balanceDto.AvailableBalance = availProp.GetDecimal();
                else if (availProp.ValueKind == JsonValueKind.String && decimal.TryParse(availProp.GetString(), out var val))
                    balanceDto.AvailableBalance = val;
            }

            if (root.TryGetProperty("CurrencyCode", out var curProp) && curProp.ValueKind == JsonValueKind.String)
            {
                balanceDto.CurrencyCode = curProp.GetString();
            }

            if (root.TryGetProperty("Error", out var errorProp) && errorProp.ValueKind == JsonValueKind.Object)
            {
                if (errorProp.TryGetProperty("ErrorCode", out var codeProp))
                    balanceDto.ErrorCode = codeProp.GetString();
                if (errorProp.TryGetProperty("ErrorMessage", out var msgProp))
                    balanceDto.ErrorMessage = msgProp.GetString();
            }
            
            return balanceDto;
        }

        public async Task<PickNBookBalanceLogResponseDto> GetApiBalanceLogAsync(string endUserIp)
        {
            var requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{_settings.HotelBaseUrl.TrimEnd('/')}/BalanceLog")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                requestMessage.Headers.TryAddWithoutValidation("Api-Token", _settings.ApiToken);
            }

            var response = await _httpClient.SendAsync(requestMessage);
            response.EnsureSuccessStatusCode();

            using var contentStream = await response.Content.ReadAsStreamAsync();
            using var json = await JsonDocument.ParseAsync(contentStream);
            var root = json.RootElement;

            var balanceLogDto = new PickNBookBalanceLogResponseDto { Success = true };

            var logsArray = root.TryGetProperty("Result", out var resProp) && resProp.ValueKind == JsonValueKind.Array
                ? resProp
                : (root.TryGetProperty("Logs", out var lp) && lp.ValueKind == JsonValueKind.Array ? lp : default);

            if (logsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var log in logsArray.EnumerateArray())
                {
                    var entry = new BalanceLogEntryDto();
                    if (log.TryGetProperty("ID", out var idProp)) entry.TransactionId = idProp.ToString();
                    else if (log.TryGetProperty("TransactionId", out var txProp)) entry.TransactionId = txProp.GetString() ?? string.Empty;

                    if (log.TryGetProperty("Date", out var dtProp)) entry.Date = dtProp.GetString() ?? string.Empty;

                    if (log.TryGetProperty("Detail", out var detProp)) entry.Description = detProp.GetString() ?? string.Empty;
                    else if (log.TryGetProperty("Description", out var descProp)) entry.Description = descProp.GetString() ?? string.Empty;

                    if (log.TryGetProperty("Debit", out var debProp))
                    {
                        decimal deb = debProp.ValueKind == JsonValueKind.Number ? debProp.GetDecimal() : (decimal.TryParse(debProp.GetString(), out var val) ? val : 0m);
                        if (deb > 0) { entry.Amount = deb; entry.Type = "Debit"; }
                    }
                    if (log.TryGetProperty("Credit", out var credProp))
                    {
                        decimal cred = credProp.ValueKind == JsonValueKind.Number ? credProp.GetDecimal() : (decimal.TryParse(credProp.GetString(), out var val) ? val : 0m);
                        if (cred > 0) { entry.Amount = cred; entry.Type = "Credit"; }
                    }

                    if (log.TryGetProperty("Balance", out var bProp))
                    {
                        entry.RunningBalance = bProp.ValueKind == JsonValueKind.Number ? bProp.GetDecimal() : (decimal.TryParse(bProp.GetString(), out var val) ? val : 0m);
                    }
                    else if (log.TryGetProperty("RunningBalance", out var rbProp))
                    {
                        entry.RunningBalance = rbProp.ValueKind == JsonValueKind.Number ? rbProp.GetDecimal() : (decimal.TryParse(rbProp.GetString(), out var val) ? val : 0m);
                    }

                    balanceLogDto.Logs.Add(entry);
                }
            }

            if (root.TryGetProperty("Error", out var errorProp) && errorProp.ValueKind == JsonValueKind.Object)
            {
                if (errorProp.TryGetProperty("ErrorCode", out var codeProp)) balanceLogDto.ErrorCode = codeProp.GetString();
                if (errorProp.TryGetProperty("ErrorMessage", out var msgProp)) balanceLogDto.ErrorMessage = msgProp.GetString();
                balanceLogDto.Success = false;
            }

            return balanceLogDto;
        }

        public async Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(string traceId, string resultIndex, string hotelCode)
        {
            return await GetHotelInfoAsync(new HotelInfoRequestDto
            {
                TraceId = traceId ?? "",
                ResultIndex = resultIndex ?? "",
                HotelCode = hotelCode ?? ""
            });
        }

        public async Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(HotelInfoRequestDto request)
        {
            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            long.TryParse(request.TraceId?.ToString(), out var tid);
            var supplierReq = new SrdvSupplierHotelInfoRequest
            {
                TraceId = tid,
                ResultIndex = request.ResultIndex?.Trim() ?? string.Empty
            };

            var infoUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/GetHotelInfo";

            JsonElement root;
            JsonDocument? jsonDoc = null;
            try
            {
                var outboundJson = JsonSerializer.Serialize(supplierReq);
                _logger?.LogDebug("[SUPPLIER-DEBUG] Outbound GetHotelInfo to {Url}:\n{Payload}", infoUrl, PickNBook.Api.Infrastructure.Logging.DataMaskingHelper.MaskPayload(outboundJson, 4000));

                var response = await _httpClient.PostAsJsonAsync(infoUrl, supplierReq);
                response.EnsureSuccessStatusCode();

                using var contentStream = await response.Content.ReadAsStreamAsync();
                jsonDoc = await JsonDocument.ParseAsync(contentStream);
                root = jsonDoc.RootElement;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "SRDV API GetHotelInfo failed for TraceId {TraceId}, ResultIndex {ResultIndex}.", tid, request.ResultIndex);
                var errDto = new PickNBookHotelInfoResponseDto();
                errDto.HotelInfoResult.Error.ErrorCode = 1;
                errDto.HotelInfoResult.Error.ErrorMessage = $"Failed to fetch hotel info from SRDV. Exception: {ex.Message}";
                return errDto;
            }

            try
            {
                var infoDto = new PickNBookHotelInfoResponseDto();
                var resDto = infoDto.HotelInfoResult;
                var target = root.TryGetProperty("HotelInfoResult", out var hirProp) && hirProp.ValueKind == JsonValueKind.Object ? hirProp : root;

                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    if (errProp.TryGetProperty("ErrorCode", out var ecProp) && ecProp.ValueKind == JsonValueKind.Number) resDto.Error.ErrorCode = ecProp.GetInt32();
                    else if (errProp.TryGetProperty("ErrorCode", out var ecStr) && ecStr.ValueKind == JsonValueKind.String && int.TryParse(ecStr.GetString(), out var ecInt)) resDto.Error.ErrorCode = ecInt;
                    if (errProp.TryGetProperty("ErrorMessage", out var emProp)) resDto.Error.ErrorMessage = emProp.GetString() ?? "";
                }
                
                if (resDto.Error.ErrorCode != 0)
                {
                    return infoDto;
                }

                if (target.TryGetProperty("SrdvType", out var stProp)) resDto.SrdvType = stProp.GetString() ?? request.SrdvType;
                if (target.TryGetProperty("ResultIndex", out var riProp)) resDto.ResultIndex = riProp.ValueKind == JsonValueKind.Number ? riProp.GetRawText() : (riProp.GetString() ?? request.ResultIndex);
                if (target.TryGetProperty("SrdvIndex", out var siProp)) resDto.SrdvIndex = siProp.ValueKind == JsonValueKind.Number ? siProp.GetRawText() : (siProp.GetString() ?? request.SrdvIndex);
                if (target.TryGetProperty("TraceId", out var tiProp)) resDto.TraceId = tiProp.ValueKind == JsonValueKind.Number ? tiProp.GetRawText() : (tiProp.GetString() ?? request.TraceId?.ToString() ?? "");

                if (target.TryGetProperty("HotelDetails", out var detailsProp) && detailsProp.ValueKind == JsonValueKind.Object)
                {
                    var hd = resDto.HotelDetails;
                    if (detailsProp.TryGetProperty("HotelCode", out var codeProp)) hd.HotelCode = codeProp.GetString() ?? request.HotelCode;
                    if (detailsProp.TryGetProperty("HotelName", out var nameProp)) hd.HotelName = nameProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("StarRating", out var srProp))
                    {
                        if (srProp.ValueKind == JsonValueKind.Number) hd.StarRating = srProp.GetDouble();
                        else if (srProp.ValueKind == JsonValueKind.String && double.TryParse(srProp.GetString(), out var d)) hd.StarRating = d;
                    }
                    if (detailsProp.TryGetProperty("HotelURL", out var urlProp)) hd.HotelURL = urlProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("OtherDetails", out var odProp)) hd.OtherDetails = odProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("HotelPolicy", out var hpProp)) hd.HotelPolicy = hpProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("SpecialInstructions", out var si2Prop)) hd.SpecialInstructions = si2Prop.GetString() ?? "";
                    if (detailsProp.TryGetProperty("HotelPicture", out var picProp)) hd.HotelPicture = picProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("Address", out var addrProp)) hd.Address = addrProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("City", out var cProp)) hd.City = cProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("State", out var st2Prop)) hd.State = st2Prop.GetString() ?? "";
                    if (detailsProp.TryGetProperty("PinCode", out var pinProp)) hd.PinCode = pinProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("CountryName", out var cntProp)) hd.CountryName = cntProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("HotelContactNo", out var hcProp)) hd.HotelContactNo = hcProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("FaxNumber", out var fxProp)) hd.FaxNumber = fxProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("Email", out var em2Prop)) hd.Email = em2Prop.GetString() ?? "";
                    if (detailsProp.TryGetProperty("Latitude", out var latProp)) hd.Latitude = latProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("Longitude", out var lngProp)) hd.Longitude = lngProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("RoomData", out var rdProp)) hd.RoomData = rdProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("RoomFacilities", out var rfProp)) hd.RoomFacilities = rfProp.GetString() ?? "";
                    if (detailsProp.TryGetProperty("Services", out var srvProp)) hd.Services = srvProp.GetString() ?? "";

                    if (detailsProp.TryGetProperty("Images", out var imgsProp) && imgsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var img in imgsProp.EnumerateArray()) { var s = img.GetString(); if (!string.IsNullOrWhiteSpace(s)) hd.Images.Add(s); }
                    }

                    if (detailsProp.TryGetProperty("Description", out var descArrProp) && descArrProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var desc in descArrProp.EnumerateArray())
                        {
                            if (desc.ValueKind == JsonValueKind.Object)
                            {
                                var descDto = new HotelInfoDescriptionDto();
                                if (desc.TryGetProperty("Name", out var dnProp)) descDto.Name = dnProp.GetString() ?? "";
                                if (desc.TryGetProperty("Detail", out var detProp) && detProp.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var dItem in detProp.EnumerateArray()) { descDto.Detail.Add(dItem.GetString() ?? ""); }
                                }
                                else if (desc.TryGetProperty("Detail", out var detStr) && detStr.ValueKind == JsonValueKind.String)
                                {
                                    var strVal = detStr.GetString(); if (!string.IsNullOrWhiteSpace(strVal)) descDto.Detail.Add(strVal);
                                }
                                hd.Description.Add(descDto);
                            }
                        }
                    }

                    if (detailsProp.TryGetProperty("PolicyAndInstruction", out var piArrProp) && piArrProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var pi in piArrProp.EnumerateArray())
                        {
                            if (pi.ValueKind == JsonValueKind.Object)
                            {
                                var piDto = new HotelInfoPolicyAndInstructionDto();
                                if (pi.TryGetProperty("Name", out var piNameProp)) piDto.Name = piNameProp.GetString() ?? "";
                                if (pi.TryGetProperty("Data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var dItem in dataProp.EnumerateArray())
                                    {
                                        if (dItem.ValueKind == JsonValueKind.Object)
                                        {
                                            var pDataDto = new HotelInfoPolicyDataDto();
                                            if (dItem.TryGetProperty("SubName", out var snProp)) pDataDto.SubName = snProp.GetString() ?? "";
                                            if (dItem.TryGetProperty("Detail", out var detProp) && detProp.ValueKind == JsonValueKind.Array)
                                            {
                                                foreach (var det in detProp.EnumerateArray()) { pDataDto.Detail.Add(det.GetString() ?? ""); }
                                            }
                                            piDto.Data.Add(pDataDto);
                                        }
                                    }
                                }
                                hd.PolicyAndInstruction.Add(piDto);
                            }
                        }
                    }

                    if (detailsProp.TryGetProperty("Attractions", out var attrProp) && attrProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var attr in attrProp.EnumerateArray())
                        {
                            if (attr.ValueKind == JsonValueKind.String) { var s = attr.GetString(); if (!string.IsNullOrWhiteSpace(s)) hd.Attractions.Add(s); }
                            else if (attr.ValueKind == JsonValueKind.Object)
                            {
                                if (attr.TryGetProperty("Name", out var anProp)) hd.Attractions.Add(anProp.GetString() ?? "");
                                else if (attr.TryGetProperty("Attraction", out var aProp)) hd.Attractions.Add(aProp.GetString() ?? "");
                                else hd.Attractions.Add(attr.GetRawText());
                            }
                        }
                    }

                    if (detailsProp.TryGetProperty("HotelFacilities", out var facProp) && facProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var fac in facProp.EnumerateArray())
                        {
                            if (fac.ValueKind == JsonValueKind.Object)
                            {
                                var facDto = new HotelInfoFacilityDto();
                                if (fac.TryGetProperty("Name", out var fnProp)) facDto.Name = fnProp.GetString() ?? "";
                                if (fac.TryGetProperty("FontAwesome", out var faProp)) facDto.FontAwesome = faProp.GetString() ?? "";
                                if (fac.TryGetProperty("IcoFont", out var icProp)) facDto.IcoFont = icProp.GetString() ?? "";
                                hd.HotelFacilities.Add(facDto);
                                if (!string.IsNullOrWhiteSpace(facDto.Name)) infoDto.Facilities.Add(facDto.Name);
                            }
                            else if (fac.ValueKind == JsonValueKind.String)
                            {
                                var s = fac.GetString() ?? "";
                                hd.HotelFacilities.Add(new HotelInfoFacilityDto { Name = s });
                                infoDto.Facilities.Add(s);
                            }
                        }
                    }
                    
                    if (detailsProp.TryGetProperty("StaySummary", out var ssProp) && ssProp.ValueKind == JsonValueKind.Object)
                    {
                        var ss = new HotelStaySummaryDto();
                        if (ssProp.TryGetProperty("CheckInDate", out var cidProp)) ss.CheckInDate = cidProp.GetString() ?? "";
                        if (ssProp.TryGetProperty("CheckOutDate", out var codProp)) ss.CheckOutDate = codProp.GetString() ?? "";
                        if (ssProp.TryGetProperty("NoOfNights", out var nonProp))
                        {
                            if (nonProp.ValueKind == JsonValueKind.Number) ss.NoOfNights = nonProp.GetInt32();
                            else if (nonProp.ValueKind == JsonValueKind.String && int.TryParse(nonProp.GetString(), out var nonVal)) ss.NoOfNights = nonVal;
                        }
                        if (ssProp.TryGetProperty("RoomCount", out var rcProp))
                        {
                            if (rcProp.ValueKind == JsonValueKind.Number) ss.RoomCount = rcProp.GetInt32();
                            else if (rcProp.ValueKind == JsonValueKind.String && int.TryParse(rcProp.GetString(), out var rcVal)) ss.RoomCount = rcVal;
                        }
                        if (ssProp.TryGetProperty("AdultCount", out var acProp))
                        {
                            if (acProp.ValueKind == JsonValueKind.Number) ss.AdultCount = acProp.GetInt32();
                            else if (acProp.ValueKind == JsonValueKind.String && int.TryParse(acProp.GetString(), out var acVal)) ss.AdultCount = acVal;
                        }
                        if (ssProp.TryGetProperty("ChildCount", out var ccProp))
                        {
                            if (ccProp.ValueKind == JsonValueKind.Number) ss.ChildCount = ccProp.GetInt32();
                            else if (ccProp.ValueKind == JsonValueKind.String && int.TryParse(ccProp.GetString(), out var ccVal)) ss.ChildCount = ccVal;
                        }
                        if (ssProp.TryGetProperty("TotalGuestCount", out var tgcProp))
                        {
                            if (tgcProp.ValueKind == JsonValueKind.Number) ss.TotalGuestCount = tgcProp.GetInt32();
                            else if (tgcProp.ValueKind == JsonValueKind.String && int.TryParse(tgcProp.GetString(), out var tgcVal)) ss.TotalGuestCount = tgcVal;
                        }
                        if (ssProp.TryGetProperty("GuestNationality", out var gnProp)) ss.GuestNationality = gnProp.GetString() ?? "";
                        if (ssProp.TryGetProperty("SupplierNationalityCode", out var sncProp)) ss.SupplierNationalityCode = sncProp.GetString() ?? "";
                        if (ssProp.TryGetProperty("Currency", out var curProp)) ss.Currency = curProp.GetString() ?? "INR";

                        if (ssProp.TryGetProperty("RoomGuests", out var rgProp) && rgProp.ValueKind == JsonValueKind.Array)
                        {
                            try
                            {
                                var parsedGuests = JsonSerializer.Deserialize<List<RoomGuestDto>>(rgProp.GetRawText());
                                if (parsedGuests != null) ss.RoomGuests = parsedGuests;
                            }
                            catch { }
                        }

                        hd.StaySummary = ss;
                    }

                    if (detailsProp.TryGetProperty("PricingSummary", out var psProp) && psProp.ValueKind == JsonValueKind.Object)
                    {
                        hd.PricingSummary = ParsePricingSummary(psProp);
                        resDto.PricingSummary = hd.PricingSummary;
                    }
                    else if (target.TryGetProperty("PricingSummary", out var tpsProp) && tpsProp.ValueKind == JsonValueKind.Object)
                    {
                        hd.PricingSummary = ParsePricingSummary(tpsProp);
                        resDto.PricingSummary = hd.PricingSummary;
                    }

                    // Upsert to DB
                    if (!string.IsNullOrWhiteSpace(hd.HotelCode) && hd.HotelCode != "None")
                    {
                        try
                        {
                            using var scope = _serviceProvider.CreateScope();
                            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                            var cachedInfo = await dbContext.HotelInfoCaches.FirstOrDefaultAsync(h => h.HotelCode == hd.HotelCode);
                            var entity = cachedInfo ?? new HotelInfoCache { HotelCode = hd.HotelCode };
                            entity.HotelName = hd.HotelName;
                            entity.StarRating = hd.StarRating;
                            entity.HotelURL = hd.HotelURL;
                            entity.HotelPicture = hd.HotelPicture;
                            entity.Address = hd.Address;
                            entity.City = hd.City;
                            entity.State = hd.State;
                            entity.PinCode = hd.PinCode;
                            entity.CountryName = hd.CountryName;
                            entity.HotelContactNo = hd.HotelContactNo;
                            entity.FaxNumber = hd.FaxNumber;
                            entity.Email = hd.Email;
                            entity.Latitude = hd.Latitude;
                            entity.Longitude = hd.Longitude;
                            entity.OtherDetails = hd.OtherDetails;
                            entity.HotelPolicy = hd.HotelPolicy;
                            entity.SpecialInstructions = hd.SpecialInstructions;
                            entity.RoomData = hd.RoomData;
                            entity.RoomFacilities = hd.RoomFacilities;
                            entity.Services = hd.Services;

                            entity.DescriptionJson = JsonSerializer.Serialize(hd.Description);
                            entity.PolicyAndInstructionJson = JsonSerializer.Serialize(hd.PolicyAndInstruction);
                            entity.AttractionsJson = JsonSerializer.Serialize(hd.Attractions);
                            entity.HotelFacilitiesJson = JsonSerializer.Serialize(hd.HotelFacilities);
                            entity.ImagesJson = JsonSerializer.Serialize(hd.Images);
                            
                            entity.LastUpdated = DateTime.UtcNow;

                            if (cachedInfo == null)
                            {
                                dbContext.HotelInfoCaches.Add(entity);
                            }
                            await dbContext.SaveChangesAsync();
                        }
                        catch (Exception dbEx)
                        {
                            _logger?.LogWarning(dbEx, "Failed to cache HotelInfo for HotelCode {HotelCode}", hd.HotelCode);
                        }
                    }
                }

                return infoDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }


        public async Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(long traceId, string resultIndex)
        {
            return await GetHotelRoomAsync(new HotelRoomRequestDto
            {
                TraceId = traceId,
                ResultIndex = resultIndex
            });
        }

        public async Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(HotelRoomRequestDto request)
        {
            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            JsonElement root;
            JsonDocument? jsonDoc = null;
            try
            {
                var roomUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/GetHotelRoom";
                var outboundJson = JsonSerializer.Serialize(request);
                _logger?.LogDebug("[SUPPLIER-DEBUG] Outbound GetHotelRoom to {Url}:\n{Payload}", roomUrl, PickNBook.Api.Infrastructure.Logging.DataMaskingHelper.MaskPayload(outboundJson, 4000));

                var response = await _httpClient.PostAsJsonAsync(roomUrl, request);
                response.EnsureSuccessStatusCode();

                using var contentStream = await response.Content.ReadAsStreamAsync();
                jsonDoc = await JsonDocument.ParseAsync(contentStream);
                root = jsonDoc.RootElement;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "SRDV API GetHotelRoom failed for TraceId {TraceId}, ResultIndex {ResultIndex}.", request.TraceId, request.ResultIndex);
                var errDto = new PickNBookHotelRoomResponseDto();
                errDto.GetHotelRoomResult.Error.ErrorCode = 1;
                errDto.GetHotelRoomResult.Error.ErrorMessage = $"Failed to fetch hotel rooms from SRDV. Exception: {ex.Message}";
                return errDto;
            }

            try
            {
                var responseDto = new PickNBookHotelRoomResponseDto();
                var resDto = responseDto.GetHotelRoomResult;

                JsonElement target = root;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("GetHotelRoomResult", out var ghrProp))
                    {
                        target = ghrProp;
                    }
                }

                if (target.ValueKind == JsonValueKind.Object)
                {
                    if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                    {
                        if (errProp.TryGetProperty("ErrorCode", out var ecProp) && ecProp.ValueKind == JsonValueKind.Number) resDto.Error.ErrorCode = ecProp.GetInt32();
                        if (errProp.TryGetProperty("ErrorMessage", out var emProp)) resDto.Error.ErrorMessage = emProp.GetString() ?? "";
                    }

                    if (resDto.Error.ErrorCode != 0)
                    {
                        return responseDto;
                    }

                    if (target.TryGetProperty("SrdvType", out var stProp)) resDto.SrdvType = SafeGetString(target, "SrdvType", "MixAPI");
                    if (target.TryGetProperty("ResultIndex", out var riProp)) resDto.ResultIndex = SafeGetString(target, "ResultIndex", request.ResultIndex);
                    if (target.TryGetProperty("SrdvIndex", out var siProp)) resDto.SrdvIndex = SafeGetString(target, "SrdvIndex", "15");
                    if (target.TryGetProperty("TraceId", out var tiProp))
                    {
                        resDto.TraceId = SafeGetString(target, "TraceId", request.TraceId.ToString());
                    }
                    if (target.TryGetProperty("IsPolicyPerStay", out var ipProp) && (ipProp.ValueKind == JsonValueKind.True || ipProp.ValueKind == JsonValueKind.False)) resDto.IsPolicyPerStay = ipProp.GetBoolean();
                    if (target.TryGetProperty("IsUnderCancellationAllowed", out var icProp) && (icProp.ValueKind == JsonValueKind.True || icProp.ValueKind == JsonValueKind.False)) resDto.IsUnderCancellationAllowed = icProp.GetBoolean();
                    if (target.TryGetProperty("PricingSummary", out var ghrPsProp) && ghrPsProp.ValueKind == JsonValueKind.Object)
                    {
                        resDto.PricingSummary = ParsePricingSummary(ghrPsProp);
                    }
                }

                JsonElement roomsDetailsSource = target;
                if (target.ValueKind == JsonValueKind.Object)
                {
                    if (target.TryGetProperty("HotelRoomsDetails", out var roomsDetailsProp))
                    {
                        roomsDetailsSource = roomsDetailsProp;
                    }
                    else if (target.TryGetProperty("HotelRoomDetails", out var roomDetailsProp))
                    {
                        roomsDetailsSource = roomDetailsProp;
                    }
                }

                HotelRoomDetailItemDto ParseRoomItem(JsonElement rmElem)
                {
                    var rmDto = new HotelRoomDetailItemDto();
                    if (rmElem.ValueKind != JsonValueKind.Object) return rmDto;

                    rmDto.OptionId = SafeGetString(rmElem, "OptionId", "");
                    rmDto.OptionType = SafeGetString(rmElem, "OptionType", "");
                    rmDto.MealBasis = SafeGetString(rmElem, "MealBasis", "");
                    rmDto.BookingNotes = SafeGetString(rmElem, "BookingNotes", "");
                    if (rmElem.TryGetProperty("AdultCount", out var acProp) && acProp.ValueKind == JsonValueKind.Number) rmDto.AdultCount = acProp.GetInt32();
                    if (rmElem.TryGetProperty("OptionTotalPrice", out var otpProp) && otpProp.ValueKind == JsonValueKind.Number) rmDto.OptionTotalPrice = otpProp.GetDecimal();
                    if (rmElem.TryGetProperty("SupplierPricing", out var spProp) && spProp.ValueKind == JsonValueKind.Object) rmDto.SupplierPricing = ParseSupplierPricing(spProp);
                    if (rmElem.TryGetProperty("Commercial", out var commProp) && commProp.ValueKind == JsonValueKind.Object) rmDto.Commercial = ParseCommercial(commProp);
                    if (rmElem.TryGetProperty("Cancellation", out var cancProp) && cancProp.ValueKind == JsonValueKind.Object) rmDto.Cancellation = ParseCancellation(cancProp);
                    if (rmElem.TryGetProperty("ChildCount", out var ccProp) && ccProp.ValueKind == JsonValueKind.Number) rmDto.ChildCount = ccProp.GetInt32();
                    if (rmElem.TryGetProperty("RequireAllPaxDetails", out var rapProp) && (rapProp.ValueKind == JsonValueKind.True || rapProp.ValueKind == JsonValueKind.False)) rmDto.RequireAllPaxDetails = rapProp.GetBoolean();
                    rmDto.RoomId = SafeGetString(rmElem, "RoomId", "");
                    rmDto.RoomStatus = SafeGetString(rmElem, "RoomStatus", "Active");
                    rmDto.RoomIndex = SafeGetString(rmElem, "RoomIndex", "");
                    rmDto.RoomTypeCode = SafeGetString(rmElem, "RoomTypeCode", "");
                    rmDto.RoomTypeName = SafeGetString(rmElem, "RoomTypeName", "");
                    rmDto.RoomTypeCategory = SafeGetString(rmElem, "RoomTypeCategory", "");
                    rmDto.RatePlanCode = SafeGetString(rmElem, "RatePlanCode", "");
                    rmDto.RatePlan = SafeGetString(rmElem, "RatePlan", "");
                    rmDto.InfoSource = SafeGetString(rmElem, "InfoSource", "");
                    rmDto.SequenceNo = SafeGetString(rmElem, "SequenceNo", "");
                    rmDto.SupplierPrice = SafeGetString(rmElem, "SupplierPrice", "");
                    rmDto.RoomPromotion = SafeGetString(rmElem, "RoomPromotion", "");
                    rmDto.SmokingPreference = SafeGetString(rmElem, "SmokingPreference", "");
                    rmDto.BedTypes = SafeGetString(rmElem, "BedTypes", "");
                    rmDto.HotelSupplements = SafeGetString(rmElem, "HotelSupplements", "");
                    rmDto.LastCancellationDate = SafeGetString(rmElem, "LastCancellationDate", "");
                    if (rmElem.TryGetProperty("IsPassportMandatory", out var ipmProp) && (ipmProp.ValueKind == JsonValueKind.True || ipmProp.ValueKind == JsonValueKind.False)) rmDto.IsPassportMandatory = ipmProp.GetBoolean();
                    if (_settings.ForcePanOptional)
                    {
                        rmDto.IsPANMandatory = false;
                    }
                    else if (rmElem.TryGetProperty("IsPANMandatory", out var ipanProp) && (ipanProp.ValueKind == JsonValueKind.True || ipanProp.ValueKind == JsonValueKind.False))
                    {
                        rmDto.IsPANMandatory = ipanProp.GetBoolean();
                    }
                    if (rmElem.TryGetProperty("FullRefundAllowed", out var fraProp) && (fraProp.ValueKind == JsonValueKind.True || fraProp.ValueKind == JsonValueKind.False)) rmDto.FullRefundAllowed = fraProp.GetBoolean();
                    if (rmElem.TryGetProperty("OfferedPrice", out var rmOpProp))
                    {
                        rmDto.OfferedPrice = rmOpProp.ValueKind == JsonValueKind.Number ? rmOpProp.GetDecimal() : (decimal.TryParse(rmOpProp.GetString(), out var v2) ? v2 : 0m);
                    }

                    if (rmElem.TryGetProperty("Description", out var descProp))
                    {
                        if (descProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in descProp.EnumerateArray()) if (d.GetString() != null) rmDto.Description.Add(d.GetString()!);
                        }
                        else if (descProp.ValueKind == JsonValueKind.String && descProp.GetString() != null)
                        {
                            rmDto.Description.Add(descProp.GetString()!);
                        }
                    }

                    if (rmElem.TryGetProperty("RoomImages", out var imgsProp) && imgsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var img in imgsProp.EnumerateArray())
                        {
                            if (img.ValueKind == JsonValueKind.Object)
                            {
                                rmDto.RoomImages.Add(new HotelRoomImageDto
                                {
                                    Name = img.TryGetProperty("Name", out var n) ? (n.GetString() ?? "Main") : "Main",
                                    Image = img.TryGetProperty("Image", out var i) ? (i.GetString() ?? "") : ""
                                });
                            }
                            else if (img.ValueKind == JsonValueKind.String && img.GetString() != null)
                            {
                                rmDto.RoomImages.Add(new HotelRoomImageDto { Name = "Main", Image = img.GetString()! });
                            }
                        }
                    }

                    if (rmElem.TryGetProperty("DayRates", out var drProp) && drProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var dr in drProp.EnumerateArray())
                        {
                            if (dr.ValueKind == JsonValueKind.Object)
                            {
                                rmDto.DayRates.Add(new HotelRoomDayRateDto
                                {
                                    Date = dr.TryGetProperty("Date", out var dt) ? (dt.GetString() ?? "") : "",
                                    Amount = dr.TryGetProperty("Amount", out var amt) ? (amt.ValueKind == JsonValueKind.Number ? amt.GetDecimal() : 0m) : 0m
                                });
                            }
                        }
                    }

                    if (rmElem.TryGetProperty("Amenities", out var amenProp) && amenProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var am in amenProp.EnumerateArray())
                        {
                            if (am.ValueKind == JsonValueKind.Object)
                            {
                                rmDto.Amenities.Add(new HotelRoomAmenityDto
                                {
                                    Name = am.TryGetProperty("Name", out var an) ? (an.GetString() ?? "") : "",
                                    FontAwesome = am.TryGetProperty("FontAwesome", out var fa) ? (fa.GetString() ?? "") : "",
                                    IcoFont = am.TryGetProperty("IcoFont", out var ifo) ? (ifo.GetString() ?? "") : ""
                                });
                            }
                            else if (am.ValueKind == JsonValueKind.String && am.GetString() != null)
                            {
                                rmDto.Amenities.Add(new HotelRoomAmenityDto { Name = am.GetString()! });
                            }
                        }
                    }

                    if (rmElem.TryGetProperty("ServicesStatus", out var ssProp) && ssProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ss in ssProp.EnumerateArray())
                        {
                            if (ss.ValueKind == JsonValueKind.Object)
                            {
                                rmDto.ServicesStatus.Add(new HotelRoomServiceStatusDto
                                {
                                    Name = ss.TryGetProperty("Name", out var sn) ? (sn.GetString() ?? "") : "",
                                    Value = ss.TryGetProperty("Value", out var sv) ? (sv.GetString() ?? "") : ""
                                });
                            }
                        }
                    }

                    if (rmElem.TryGetProperty("CancellationPolicies", out var cpProp) && cpProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var cp in cpProp.EnumerateArray())
                        {
                            if (cp.ValueKind == JsonValueKind.Object)
                            {
                                rmDto.CancellationPolicies.Add(new HotelRoomCancellationPolicyDto
                                {
                                    Charge = cp.TryGetProperty("Charge", out var chg) ? (chg.ValueKind == JsonValueKind.Number ? chg.GetDecimal() : 0m) : 0m,
                                    ChargeType = cp.TryGetProperty("ChargeType", out var ct) && ct.ValueKind == JsonValueKind.Number ? ct.GetInt32() : 1,
                                    Currency = cp.TryGetProperty("Currency", out var cur) ? (cur.GetString() ?? "INR") : "INR",
                                    FromDate = cp.TryGetProperty("FromDate", out var fd) ? (fd.GetString() ?? "") : "",
                                    ToDate = cp.TryGetProperty("ToDate", out var td) ? (td.GetString() ?? "") : ""
                                });
                            }
                        }
                    }

                    if (rmElem.TryGetProperty("Price", out var prProp) && prProp.ValueKind == JsonValueKind.Object)
                    {
                        var pr = rmDto.Price;
                        if (prProp.TryGetProperty("CurrencyCode", out var cc) && cc.GetString() != null) pr.CurrencyCode = cc.GetString()!;
                        if (prProp.TryGetProperty("RoomPrice", out var rp) && rp.ValueKind == JsonValueKind.Number) pr.RoomPrice = rp.GetDecimal();
                        if (prProp.TryGetProperty("Tax", out var tax) && tax.ValueKind == JsonValueKind.Number) pr.Tax = tax.GetDecimal();
                        if (prProp.TryGetProperty("ExtraGuestCharge", out var egc) && egc.ValueKind == JsonValueKind.Number) pr.ExtraGuestCharge = egc.GetDecimal();
                        if (prProp.TryGetProperty("ChildCharge", out var chd) && chd.ValueKind == JsonValueKind.Number) pr.ChildCharge = chd.GetDecimal();
                        if (prProp.TryGetProperty("OtherCharges", out var oc) && oc.ValueKind == JsonValueKind.Number) pr.OtherCharges = oc.GetDecimal();
                        if (prProp.TryGetProperty("Discount", out var disc) && disc.ValueKind == JsonValueKind.Number) pr.Discount = disc.GetDecimal();
                        if (prProp.TryGetProperty("PublishedPrice", out var pp) && pp.ValueKind == JsonValueKind.Number) pr.PublishedPrice = pp.GetDecimal();
                        if (prProp.TryGetProperty("PublishedPriceRoundedOff", out var ppro) && ppro.ValueKind == JsonValueKind.Number) pr.PublishedPriceRoundedOff = ppro.GetDecimal();
                        if (prProp.TryGetProperty("OfferedPrice", out var op) && op.ValueKind == JsonValueKind.Number) pr.OfferedPrice = op.GetDecimal();
                        if (prProp.TryGetProperty("OfferedPriceRoundedOff", out var opro) && opro.ValueKind == JsonValueKind.Number) pr.OfferedPriceRoundedOff = opro.GetDecimal();
                        if (prProp.TryGetProperty("AgentCommission", out var ac) && ac.ValueKind == JsonValueKind.Number) pr.AgentCommission = ac.GetDecimal();
                        if (prProp.TryGetProperty("AgentMarkUp", out var amk) && amk.ValueKind == JsonValueKind.Number) pr.AgentMarkUp = amk.GetDecimal();
                        if (prProp.TryGetProperty("ServiceTax", out var stx) && stx.ValueKind == JsonValueKind.Number) pr.ServiceTax = stx.GetDecimal();
                        if (prProp.TryGetProperty("TDS", out var tds) && tds.ValueKind == JsonValueKind.Number) pr.TDS = tds.GetDecimal();
                        if (prProp.TryGetProperty("ServiceCharge", out var sc) && sc.ValueKind == JsonValueKind.Number) pr.ServiceCharge = sc.GetDecimal();
                        if (prProp.TryGetProperty("TotalGSTAmount", out var tga) && tga.ValueKind == JsonValueKind.Number) pr.TotalGSTAmount = tga.GetDecimal();

                        if (prProp.TryGetProperty("GST", out var gstProp) && gstProp.ValueKind == JsonValueKind.Object)
                        {
                            if (pr.GST == null) pr.GST = new HotelSearchGstDto();
                            if (gstProp.TryGetProperty("CGSTAmount", out var cgsta) && cgsta.ValueKind == JsonValueKind.Number) pr.GST.CGSTAmount = cgsta.GetDecimal();
                            if (gstProp.TryGetProperty("CGSTRate", out var cgstr) && cgstr.ValueKind == JsonValueKind.Number) pr.GST.CGSTRate = cgstr.GetDecimal();
                            if (gstProp.TryGetProperty("CessAmount", out var cessa) && cessa.ValueKind == JsonValueKind.Number) pr.GST.CessAmount = cessa.GetDecimal();
                            if (gstProp.TryGetProperty("CessRate", out var cessr) && cessr.ValueKind == JsonValueKind.Number) pr.GST.CessRate = cessr.GetDecimal();
                            if (gstProp.TryGetProperty("IGSTAmount", out var igsta) && igsta.ValueKind == JsonValueKind.Number) pr.GST.IGSTAmount = igsta.GetDecimal();
                            if (gstProp.TryGetProperty("IGSTRate", out var igstr) && igstr.ValueKind == JsonValueKind.Number) pr.GST.IGSTRate = igstr.GetDecimal();
                            if (gstProp.TryGetProperty("SGSTAmount", out var sgsta) && sgsta.ValueKind == JsonValueKind.Number) pr.GST.SGSTAmount = sgsta.GetDecimal();
                            if (gstProp.TryGetProperty("SGSTRate", out var sgstr) && sgstr.ValueKind == JsonValueKind.Number) pr.GST.SGSTRate = sgstr.GetDecimal();
                            if (gstProp.TryGetProperty("TaxableAmount", out var taxa) && taxa.ValueKind == JsonValueKind.Number) pr.GST.TaxableAmount = taxa.GetDecimal();
                        }
                    }

                    return rmDto;
                }

                if (roomsDetailsSource.ValueKind == JsonValueKind.Array)
                {
                    var defaultCategory = new HotelRoomCategoryDetailsDto { CategoryName = "Standard" };

                    foreach (var elem in roomsDetailsSource.EnumerateArray())
                    {
                        if (elem.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var rmElem in elem.EnumerateArray())
                            {
                                var rmDto = ParseRoomItem(rmElem);
                                defaultCategory.Rooms.Add(rmDto);
                            }
                        }
                        else if (elem.ValueKind == JsonValueKind.Object)
                        {
                            if (elem.TryGetProperty("Rooms", out var roomsProp) && roomsProp.ValueKind == JsonValueKind.Array)
                            {
                                var catDto = new HotelRoomCategoryDetailsDto();
                                if (elem.TryGetProperty("CategoryName", out var cnProp)) catDto.CategoryName = cnProp.GetString() ?? "";
                                if (elem.TryGetProperty("OfferedPrice", out var opProp))
                                {
                                    catDto.OfferedPrice = opProp.ValueKind == JsonValueKind.Number ? opProp.GetDecimal() : (decimal.TryParse(opProp.GetString(), out var v) ? v : 0m);
                                }

                                foreach (var rmElem in roomsProp.EnumerateArray())
                                {
                                    var rmDto = ParseRoomItem(rmElem);
                                    catDto.Rooms.Add(rmDto);
                                }
                                resDto.HotelRoomsDetails.Add(catDto);
                            }
                            else
                            {
                                var rmDto = ParseRoomItem(elem);
                                defaultCategory.Rooms.Add(rmDto);
                            }
                        }
                    }

                    if (defaultCategory.Rooms.Count > 0)
                    {
                        resDto.HotelRoomsDetails.Add(defaultCategory);
                    }
                }

                void ParseRoomCombinationsList(JsonElement rccList, List<HotelRoomCombinationItemDto> targetList)
                {
                    if (rccList.ValueKind != JsonValueKind.Array) return;

                    foreach (var item in rccList.EnumerateArray())
                    {
                        var comboItem = new HotelRoomCombinationItemDto();
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            if (item.TryGetProperty("RoomIndex", out var rIdxList))
                            {
                                if (rIdxList.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var idxVal in rIdxList.EnumerateArray())
                                    {
                                        if (idxVal.ValueKind == JsonValueKind.Number) comboItem.RoomIndex.Add(idxVal.GetInt32());
                                        else if (int.TryParse(idxVal.GetString(), out var iv)) comboItem.RoomIndex.Add(iv);
                                    }
                                }
                                else if (rIdxList.ValueKind == JsonValueKind.Number) comboItem.RoomIndex.Add(rIdxList.GetInt32());
                                else if (int.TryParse(rIdxList.GetString(), out var iv)) comboItem.RoomIndex.Add(iv);
                            }
                        }
                        else if (item.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var idxVal in item.EnumerateArray())
                            {
                                if (idxVal.ValueKind == JsonValueKind.Number) comboItem.RoomIndex.Add(idxVal.GetInt32());
                                else if (int.TryParse(idxVal.GetString(), out var iv)) comboItem.RoomIndex.Add(iv);
                            }
                        }
                        else if (item.ValueKind == JsonValueKind.Number)
                        {
                            comboItem.RoomIndex.Add(item.GetInt32());
                        }
                        else if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out var iv))
                        {
                            comboItem.RoomIndex.Add(iv);
                        }

                        if (comboItem.RoomIndex.Count > 0)
                        {
                            targetList.Add(comboItem);
                        }
                    }
                }

                if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("RoomCombinations", out var rcProp))
                {
                    if (rcProp.ValueKind == JsonValueKind.Object)
                    {
                        if (rcProp.TryGetProperty("InfoSource", out var rciProp)) resDto.RoomCombinations.InfoSource = rciProp.GetString() ?? "";
                        if (rcProp.TryGetProperty("RoomCombination", out var rccList))
                        {
                            ParseRoomCombinationsList(rccList, resDto.RoomCombinations.RoomCombination);
                        }
                    }
                    else if (rcProp.ValueKind == JsonValueKind.Array)
                    {
                        ParseRoomCombinationsList(rcProp, resDto.RoomCombinations.RoomCombination);
                    }
                }

                string? hotelCode = target.TryGetProperty("HotelCode", out var hcProp) ? hcProp.GetString() : null;
                using var scope = _serviceProvider.CreateScope();
                var markupService = scope.ServiceProvider.GetRequiredService<IHotelMarkupService>();
                if (markupService != null)
                {
                    foreach (var cat in resDto.HotelRoomsDetails)
                    {
                        foreach (var rm in cat.Rooms)
                        {
                            if (rm.Price != null)
                            {
                                if (rm.SupplierPricing != null)
                                {
                                    if (rm.Price.Tax == 0m && rm.SupplierPricing.Taxes > 0m) rm.Price.Tax = rm.SupplierPricing.Taxes + rm.SupplierPricing.ManagementFeeTax;
                                    if (rm.Price.TotalGSTAmount == 0m && rm.Price.Tax > 0m) rm.Price.TotalGSTAmount = rm.Price.Tax;
                                    if (rm.Price.RoomPrice == 0m && rm.SupplierPricing.BasePrice > 0m) rm.Price.RoomPrice = rm.SupplierPricing.BasePrice;
                                }
                                await ApplyMarkupAndGstAsync(markupService, rm.Price, null, hotelCode, "B2C");
                                rm.OfferedPrice = rm.Price.OfferedPrice;
                                rm.B2CBasePrice = rm.Price.B2CBasePrice;
                                rm.B2CTotalPrice = rm.Price.B2CTotalPrice;
                            }
                        }
                    }
                }

                return responseDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }


        public async Task<PickNBookBlockRoomResponseDto> BlockRoomAsync(BlockRoomRequestDto request)
        {
            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            if ((request.HotelRoomsDetails == null || request.HotelRoomsDetails.Count == 0) &&
                (!string.IsNullOrWhiteSpace(request.OptionId) || !string.IsNullOrWhiteSpace(request.RoomTypeCode) || !string.IsNullOrWhiteSpace(request.RoomIndex)))
            {
                request.HotelRoomsDetails = new List<BlockRoomRequestRoomDto>
                {
                    new BlockRoomRequestRoomDto
                    {
                        OptionId = request.OptionId?.Trim() ?? "",
                        RoomTypeCode = request.RoomTypeCode?.Trim() ?? "",
                        RoomIndex = request.RoomIndex?.Trim() ?? ""
                    }
                };
            }

            var supplierReq = new SrdvSupplierBlockRoomRequest
            {
                TraceId = request.TraceId,
                ResultIndex = request.ResultIndex?.Trim() ?? string.Empty,
                HotelRoomsDetails = (request.HotelRoomsDetails ?? new List<BlockRoomRequestRoomDto>())
                    .Select(r => new BlockRoomRequestRoomDto
                    {
                        OptionId = r.OptionId?.Trim() ?? "",
                        RoomTypeCode = r.RoomTypeCode?.Trim() ?? "",
                        RoomIndex = r.RoomIndex?.Trim() ?? ""
                    }).ToList()
            };

            JsonElement root;
            JsonDocument? jsonDoc = null;
            try
            {
                var blockUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/BlockRoom";
                var jsonStr = JsonSerializer.Serialize(supplierReq);
                _logger?.LogInformation("[SUPPLIER-DEBUG] Outbound BlockRoom to {Url}:\n{Payload}", blockUrl, jsonStr);

                var response = await _httpClient.PostAsJsonAsync(blockUrl, supplierReq);
                response.EnsureSuccessStatusCode();

                using var contentStream = await response.Content.ReadAsStreamAsync();
                jsonDoc = await JsonDocument.ParseAsync(contentStream);
                root = jsonDoc.RootElement;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "SRDV API BlockRoom failed for TraceId {TraceId}, ResultIndex {ResultIndex}.", request.TraceId, request.ResultIndex);
                var errDto = new PickNBookBlockRoomResponseDto();
                errDto.BlockRoomResult.Error.ErrorCode = 1;
                errDto.BlockRoomResult.Error.ErrorMessage = $"Failed to block room on SRDV. Exception: {ex.Message}";
                return errDto;
            }

            try
            {
                var responseDto = new PickNBookBlockRoomResponseDto();
                var resDto = responseDto.BlockRoomResult;

                JsonElement target = root.TryGetProperty("BlockRoomResult", out var brProp) && brProp.ValueKind == JsonValueKind.Object ? brProp : root;

                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    if (errProp.TryGetProperty("ErrorCode", out var ecProp) && ecProp.ValueKind == JsonValueKind.Number) resDto.Error.ErrorCode = ecProp.GetInt32();
                    if (errProp.TryGetProperty("ErrorMessage", out var emProp)) resDto.Error.ErrorMessage = emProp.GetString() ?? "";
                }

                if (resDto.Error.ErrorCode != 0)
                {
                    return responseDto;
                }
                if (target.TryGetProperty("AvailabilityType", out var atProp)) resDto.AvailabilityType = atProp.GetString() ?? "Confirm";
                if (target.TryGetProperty("TraceId", out var tiProp)) resDto.TraceId = tiProp.ValueKind == JsonValueKind.Number ? tiProp.GetRawText() : (tiProp.GetString() ?? request.TraceId.ToString());
                if (target.TryGetProperty("ResultIndex", out var riProp)) resDto.ResultIndex = riProp.ValueKind == JsonValueKind.Number ? riProp.GetRawText() : (riProp.GetString() ?? request.ResultIndex);
                else resDto.ResultIndex = request.ResultIndex;
                if (target.TryGetProperty("ResponseStatus", out var rsProp) && rsProp.ValueKind == JsonValueKind.Number) resDto.ResponseStatus = rsProp.GetInt32();
                if (target.TryGetProperty("GSTAllowed", out var gaProp) && (gaProp.ValueKind == JsonValueKind.True || gaProp.ValueKind == JsonValueKind.False)) resDto.GSTAllowed = gaProp.GetBoolean();
                if (target.TryGetProperty("IsPackageDetailsMandatory", out var pdmProp) && (pdmProp.ValueKind == JsonValueKind.True || pdmProp.ValueKind == JsonValueKind.False)) resDto.IsPackageDetailsMandatory = pdmProp.GetBoolean();
                if (target.TryGetProperty("IsPackageFare", out var pfProp) && (pfProp.ValueKind == JsonValueKind.True || pfProp.ValueKind == JsonValueKind.False)) resDto.IsPackageFare = pfProp.GetBoolean();
                if (target.TryGetProperty("IsPriceChanged", out var pcProp) && (pcProp.ValueKind == JsonValueKind.True || pcProp.ValueKind == JsonValueKind.False)) resDto.IsPriceChanged = pcProp.GetBoolean();

                // Multi-tier resolution for HotelCode (since SRDV BlockRoom request does not take HotelCode)
                string resolvedHotelCode = string.Empty;

                // Tier 1: Directly from SRDV Response (target.HotelCode or target.SupplierHotelCode)
                if (target.TryGetProperty("HotelCode", out var hCodeProp) && hCodeProp.ValueKind != JsonValueKind.Null)
                {
                    resolvedHotelCode = hCodeProp.ValueKind == JsonValueKind.Number ? hCodeProp.GetRawText() : (hCodeProp.GetString() ?? "");
                }
                if (string.IsNullOrWhiteSpace(resolvedHotelCode) && target.TryGetProperty("SupplierHotelCode", out var shcProp) && shcProp.ValueKind != JsonValueKind.Null)
                {
                    resolvedHotelCode = shcProp.ValueKind == JsonValueKind.Number ? shcProp.GetRawText() : (shcProp.GetString() ?? "");
                }

                // Tier 2: Composite ResultIndex parsing ({SrdvIndex}_{HotelCode}, e.g. "60_100000030851")
                if (string.IsNullOrWhiteSpace(resolvedHotelCode) && !string.IsNullOrWhiteSpace(request.ResultIndex))
                {
                    var parts = request.ResultIndex.Split('_');
                    if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        resolvedHotelCode = parts[1].Trim();
                    }
                }

                // Tier 3: In-Memory cache lookup from hotel search
                if (string.IsNullOrWhiteSpace(resolvedHotelCode) && !string.IsNullOrWhiteSpace(request.ResultIndex) && _cache.TryGetValue(request.ResultIndex, out HotelOfferDto? cachedOffer) && cachedOffer != null && !string.IsNullOrWhiteSpace(cachedOffer.HotelId))
                {
                    resolvedHotelCode = cachedOffer.HotelId.Trim();
                }

                // Tier 4: Explicit request property if caller supplied it
                if (string.IsNullOrWhiteSpace(resolvedHotelCode) && !string.IsNullOrWhiteSpace(request.HotelCode))
                {
                    resolvedHotelCode = request.HotelCode.Trim();
                }

                // Tier 5: Safe non-null fallback to guarantee database NOT NULL constraint
                if (string.IsNullOrWhiteSpace(resolvedHotelCode))
                {
                    resolvedHotelCode = "UNKNOWN";
                }

                resDto.HotelCode = resolvedHotelCode;

                if (target.TryGetProperty("PriceSummary", out var psProp) && psProp.ValueKind == JsonValueKind.Object)
                {
                    var ps = new BlockRoomPriceSummaryDto();
                    if (psProp.TryGetProperty("ServedPrice", out var spProp) && spProp.ValueKind == JsonValueKind.Number) ps.ServedPrice = spProp.GetDecimal();
                    else if (psProp.TryGetProperty("ServedAmount", out var saProp) && saProp.ValueKind == JsonValueKind.Number) ps.ServedPrice = saProp.GetDecimal();
                    else if (psProp.TryGetProperty("OfferedPrice", out var opProp) && opProp.ValueKind == JsonValueKind.Number) ps.ServedPrice = opProp.GetDecimal();

                    if (psProp.TryGetProperty("BlockedPrice", out var bpProp) && bpProp.ValueKind == JsonValueKind.Number) ps.BlockedPrice = bpProp.GetDecimal();
                    else if (psProp.TryGetProperty("BlockedAmount", out var baProp) && baProp.ValueKind == JsonValueKind.Number) ps.BlockedPrice = baProp.GetDecimal();

                    if (psProp.TryGetProperty("Difference", out var diffProp) && diffProp.ValueKind == JsonValueKind.Number) ps.Difference = diffProp.GetDecimal();
                    else if (psProp.TryGetProperty("PriceDifference", out var pdProp) && pdProp.ValueKind == JsonValueKind.Number) ps.Difference = pdProp.GetDecimal();
                    else if (ps.BlockedPrice > 0 && ps.ServedPrice > 0) ps.Difference = ps.BlockedPrice - ps.ServedPrice;

                    if (psProp.TryGetProperty("Currency", out var curProp)) ps.Currency = curProp.GetString() ?? "INR";

                    resDto.PriceSummary = ps;
                }

                if (target.TryGetProperty("PricingSummary", out var brPsProp) && brPsProp.ValueKind == JsonValueKind.Object)
                {
                    resDto.PricingSummary = ParsePricingSummary(brPsProp);
                }
                if (target.TryGetProperty("SupplierHotelCode", out var supHotelCodeProp)) resDto.SupplierHotelCode = supHotelCodeProp.GetString() ?? "";
                if (target.TryGetProperty("CanonicalHotelCode", out var chcProp)) resDto.CanonicalHotelCode = chcProp.ValueKind == JsonValueKind.String ? (chcProp.GetString() ?? "") : chcProp.GetRawText();
                if (target.TryGetProperty("CanProceedToBook", out var cptbProp) && (cptbProp.ValueKind == JsonValueKind.True || cptbProp.ValueKind == JsonValueKind.False)) resDto.CanProceedToBook = cptbProp.GetBoolean();

                if (target.TryGetProperty("IsCancellationPolicyChanged", out var cpcProp) && (cpcProp.ValueKind == JsonValueKind.True || cpcProp.ValueKind == JsonValueKind.False)) resDto.IsCancellationPolicyChanged = cpcProp.GetBoolean();
                if (target.TryGetProperty("IsHotelPolicyChanged", out var hpcProp) && (hpcProp.ValueKind == JsonValueKind.True || hpcProp.ValueKind == JsonValueKind.False)) resDto.IsHotelPolicyChanged = hpcProp.GetBoolean();

                if (target.TryGetProperty("HotelNorms", out var hnProp)) resDto.HotelNorms = hnProp.GetString() ?? "";
                if (target.TryGetProperty("HotelName", out var hnameProp)) resDto.HotelName = hnameProp.GetString() ?? request.HotelName ?? "";
                if (target.TryGetProperty("AddressLine1", out var ad1Prop)) resDto.AddressLine1 = ad1Prop.GetString() ?? "";
                if (target.TryGetProperty("AddressLine2", out var ad2Prop)) resDto.AddressLine2 = ad2Prop.GetString() ?? "";
                if (target.TryGetProperty("City", out var cityProp)) resDto.City = cityProp.GetString() ?? "";
                if (target.TryGetProperty("State", out var stProp)) resDto.State = stProp.GetString() ?? "";
                if (target.TryGetProperty("PinCode", out var pinProp)) resDto.PinCode = pinProp.GetString() ?? "";
                if (target.TryGetProperty("CountryName", out var cntProp)) resDto.CountryName = cntProp.GetString() ?? "";
                if (target.TryGetProperty("HotelContactNo", out var hcProp)) resDto.HotelContactNo = hcProp.GetString() ?? "";
                if (target.TryGetProperty("StarRating", out var srProp) && srProp.ValueKind == JsonValueKind.Number) resDto.StarRating = srProp.GetInt32();
                if (target.TryGetProperty("HotelPolicyDetail", out var hpdProp)) resDto.HotelPolicyDetail = hpdProp.GetString() ?? "";
                if (target.TryGetProperty("Latitude", out var latProp)) resDto.Latitude = latProp.GetString() ?? "";
                if (target.TryGetProperty("Longitude", out var lonProp)) resDto.Longitude = lonProp.GetString() ?? "";
                if (target.TryGetProperty("BookingAllowedForRoamer", out var barProp) && (barProp.ValueKind == JsonValueKind.True || barProp.ValueKind == JsonValueKind.False)) resDto.BookingAllowedForRoamer = barProp.GetBoolean();

                if (target.TryGetProperty("HotelRoomsDetails", out var roomsDetailsProp) && roomsDetailsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rmElem in roomsDetailsProp.EnumerateArray())
                    {
                        var rmDto = new BlockRoomDetailItemDto();
                        rmDto.OptionId = SafeGetString(rmElem, "OptionId", "");
                        rmDto.OptionType = SafeGetString(rmElem, "OptionType", "");
                        rmDto.MealBasis = SafeGetString(rmElem, "MealBasis", "");
                        rmDto.BookingNotes = SafeGetString(rmElem, "BookingNotes", "");
                        if (rmElem.TryGetProperty("AdultCount", out var acProp) && acProp.ValueKind == JsonValueKind.Number) rmDto.AdultCount = acProp.GetInt32();
                        if (rmElem.TryGetProperty("OptionTotalPrice", out var otpProp) && otpProp.ValueKind == JsonValueKind.Number) rmDto.OptionTotalPrice = otpProp.GetDecimal();
                        if (rmElem.TryGetProperty("SupplierPricing", out var spProp) && spProp.ValueKind == JsonValueKind.Object) rmDto.SupplierPricing = ParseSupplierPricing(spProp);
                        if (rmElem.TryGetProperty("Commercial", out var commProp) && commProp.ValueKind == JsonValueKind.Object) rmDto.Commercial = ParseCommercial(commProp);
                        if (rmElem.TryGetProperty("Cancellation", out var cancProp) && cancProp.ValueKind == JsonValueKind.Object) rmDto.Cancellation = ParseCancellation(cancProp);
                        if (rmElem.TryGetProperty("ChildCount", out var ccProp) && ccProp.ValueKind == JsonValueKind.Number) rmDto.ChildCount = ccProp.GetInt32();
                        if (rmElem.TryGetProperty("RequireAllPaxDetails", out var rapProp) && (rapProp.ValueKind == JsonValueKind.True || rapProp.ValueKind == JsonValueKind.False)) rmDto.RequireAllPaxDetails = rapProp.GetBoolean();
                        rmDto.RoomId = SafeGetString(rmElem, "RoomId", "");
                        rmDto.RoomStatus = SafeGetString(rmElem, "RoomStatus", "Active");
                        rmDto.RoomIndex = SafeGetString(rmElem, "RoomIndex", "");
                        rmDto.RoomTypeCode = SafeGetString(rmElem, "RoomTypeCode", "1");
                        rmDto.RoomTypeName = SafeGetString(rmElem, "RoomTypeName", "");
                        rmDto.RatePlanCode = SafeGetString(rmElem, "RatePlanCode", "");
                        rmDto.RatePlan = SafeGetString(rmElem, "RatePlan", "");
                        rmDto.InfoSource = SafeGetString(rmElem, "InfoSource", "");
                        rmDto.SequenceNo = SafeGetString(rmElem, "SequenceNo", "");
                        rmDto.SupplierPrice = SafeGetString(rmElem, "SupplierPrice", "");
                        rmDto.RoomPromotion = SafeGetString(rmElem, "RoomPromotion", "");
                        rmDto.SmokingPreference = SafeGetString(rmElem, "SmokingPreference", "");
                        rmDto.BedTypes = SafeGetString(rmElem, "BedTypes", "");
                        rmDto.HotelSupplements = SafeGetString(rmElem, "HotelSupplements", "");
                        rmDto.LastCancellationDate = SafeGetString(rmElem, "LastCancellationDate", "");
                        rmDto.BedTypeCode = SafeGetString(rmElem, "BedTypeCode", "");
                        rmDto.Supplements = SafeGetString(rmElem, "Supplements", "");
                        if (rmElem.TryGetProperty("IsPassportMandatory", out var ipmProp) && (ipmProp.ValueKind == JsonValueKind.True || ipmProp.ValueKind == JsonValueKind.False)) rmDto.IsPassportMandatory = ipmProp.GetBoolean();
                        if (_settings.ForcePanOptional)
                        {
                            rmDto.IsPANMandatory = false;
                        }
                        else if (rmElem.TryGetProperty("IsPANMandatory", out var ipanProp) && (ipanProp.ValueKind == JsonValueKind.True || ipanProp.ValueKind == JsonValueKind.False))
                        {
                            rmDto.IsPANMandatory = ipanProp.GetBoolean();
                        }
                        if (rmElem.TryGetProperty("FullRefundAllowed", out var fraProp) && (fraProp.ValueKind == JsonValueKind.True || fraProp.ValueKind == JsonValueKind.False)) rmDto.FullRefundAllowed = fraProp.GetBoolean();
                        rmDto.CancellationPolicy = SafeGetString(rmElem, "CancellationPolicy", "");

                        if (rmElem.TryGetProperty("DayRates", out var drProp) && drProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dr in drProp.EnumerateArray())
                            {
                                rmDto.DayRates.Add(new HotelRoomDayRateDto
                                {
                                    Date = dr.TryGetProperty("Date", out var dt) ? (dt.GetString() ?? "") : "",
                                    Amount = dr.TryGetProperty("Amount", out var amt) ? (amt.ValueKind == JsonValueKind.Number ? amt.GetDecimal() : 0m) : 0m
                                });
                            }
                        }

                        if (rmElem.TryGetProperty("Amenities", out var amenProp) && amenProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var am in amenProp.EnumerateArray())
                            {
                                rmDto.Amenities.Add(new HotelRoomAmenityDto
                                {
                                    Name = am.TryGetProperty("Name", out var an) ? (an.GetString() ?? "") : "",
                                    FontAwesome = am.TryGetProperty("FontAwesome", out var fa) ? (fa.GetString() ?? "") : "",
                                    IcoFont = am.TryGetProperty("IcoFont", out var ifo) ? (ifo.GetString() ?? "") : ""
                                });
                            }
                        }

                        if (rmElem.TryGetProperty("CancellationPolicies", out var cpProp) && cpProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var cp in cpProp.EnumerateArray())
                            {
                                rmDto.CancellationPolicies.Add(new HotelRoomCancellationPolicyDto
                                {
                                    Charge = cp.TryGetProperty("Charge", out var chg) ? (chg.ValueKind == JsonValueKind.Number ? chg.GetDecimal() : 0m) : 0m,
                                    ChargeType = cp.TryGetProperty("ChargeType", out var ct) && ct.ValueKind == JsonValueKind.Number ? ct.GetInt32() : 1,
                                    Currency = cp.TryGetProperty("Currency", out var cur) ? (cur.GetString() ?? "INR") : "INR",
                                    FromDate = cp.TryGetProperty("FromDate", out var fd) ? (fd.GetString() ?? "") : "",
                                    ToDate = cp.TryGetProperty("ToDate", out var td) ? (td.GetString() ?? "") : ""
                                });
                            }
                        }

                        if (rmElem.TryGetProperty("Inclusion", out var incProp) && incProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var inc in incProp.EnumerateArray()) if (inc.GetString() != null) rmDto.Inclusion.Add(inc.GetString()!);
                        }

                        if (rmElem.TryGetProperty("Price", out var prProp) && prProp.ValueKind == JsonValueKind.Object)
                        {
                            var pr = rmDto.Price;
                            if (prProp.TryGetProperty("CurrencyCode", out var cc) && cc.GetString() != null) pr.CurrencyCode = cc.GetString()!;
                            if (prProp.TryGetProperty("RoomPrice", out var rp) && rp.ValueKind == JsonValueKind.Number) pr.RoomPrice = rp.GetDecimal();
                            if (prProp.TryGetProperty("Tax", out var tx) && tx.ValueKind == JsonValueKind.Number) pr.Tax = tx.GetDecimal();
                            if (prProp.TryGetProperty("ExtraGuestCharge", out var egc) && egc.ValueKind == JsonValueKind.Number) pr.ExtraGuestCharge = egc.GetDecimal();
                            if (prProp.TryGetProperty("ChildCharge", out var chc) && chc.ValueKind == JsonValueKind.Number) pr.ChildCharge = chc.GetDecimal();
                            if (prProp.TryGetProperty("OtherCharges", out var oc) && oc.ValueKind == JsonValueKind.Number) pr.OtherCharges = oc.GetDecimal();
                            if (prProp.TryGetProperty("Discount", out var disc) && disc.ValueKind == JsonValueKind.Number) pr.Discount = disc.GetDecimal();
                            if (prProp.TryGetProperty("PublishedPrice", out var pp) && pp.ValueKind == JsonValueKind.Number) pr.PublishedPrice = pp.GetDecimal();
                            if (prProp.TryGetProperty("PublishedPriceRoundedOff", out var ppro) && ppro.ValueKind == JsonValueKind.Number) pr.PublishedPriceRoundedOff = ppro.GetDecimal();
                            if (prProp.TryGetProperty("OfferedPrice", out var op) && op.ValueKind == JsonValueKind.Number) pr.OfferedPrice = op.GetDecimal();
                            if (prProp.TryGetProperty("OfferedPriceRoundedOff", out var opro) && opro.ValueKind == JsonValueKind.Number) pr.OfferedPriceRoundedOff = opro.GetDecimal();
                            if (prProp.TryGetProperty("AgentCommission", out var ac) && ac.ValueKind == JsonValueKind.Number) pr.AgentCommission = ac.GetDecimal();
                            if (prProp.TryGetProperty("AgentMarkUp", out var am) && am.ValueKind == JsonValueKind.Number) pr.AgentMarkUp = am.GetDecimal();
                            if (prProp.TryGetProperty("ServiceTax", out var stx) && stx.ValueKind == JsonValueKind.Number) pr.ServiceTax = stx.GetDecimal();
                            if (prProp.TryGetProperty("TDS", out var tds) && tds.ValueKind == JsonValueKind.Number) pr.TDS = tds.GetDecimal();
                            if (prProp.TryGetProperty("ServiceCharge", out var sc) && sc.ValueKind == JsonValueKind.Number) pr.ServiceCharge = sc.GetDecimal();
                            if (prProp.TryGetProperty("TotalGSTAmount", out var tga) && tga.ValueKind == JsonValueKind.Number) pr.TotalGSTAmount = tga.GetDecimal();

                            if (prProp.TryGetProperty("GST", out var gstProp) && gstProp.ValueKind == JsonValueKind.Object)
                            {
                                if (pr.GST == null) pr.GST = new HotelSearchGstDto();
                                if (gstProp.TryGetProperty("CGSTAmount", out var cgsta) && cgsta.ValueKind == JsonValueKind.Number) pr.GST.CGSTAmount = cgsta.GetDecimal();
                                if (gstProp.TryGetProperty("CGSTRate", out var cgstr) && cgstr.ValueKind == JsonValueKind.Number) pr.GST.CGSTRate = cgstr.GetDecimal();
                                if (gstProp.TryGetProperty("CessAmount", out var cessa) && cessa.ValueKind == JsonValueKind.Number) pr.GST.CessAmount = cessa.GetDecimal();
                                if (gstProp.TryGetProperty("CessRate", out var cessr) && cessr.ValueKind == JsonValueKind.Number) pr.GST.CessRate = cessr.GetDecimal();
                                if (gstProp.TryGetProperty("IGSTAmount", out var igsta) && igsta.ValueKind == JsonValueKind.Number) pr.GST.IGSTAmount = igsta.GetDecimal();
                                if (gstProp.TryGetProperty("IGSTRate", out var igstr) && igstr.ValueKind == JsonValueKind.Number) pr.GST.IGSTRate = igstr.GetDecimal();
                                if (gstProp.TryGetProperty("SGSTAmount", out var sgsta) && sgsta.ValueKind == JsonValueKind.Number) pr.GST.SGSTAmount = sgsta.GetDecimal();
                                if (gstProp.TryGetProperty("SGSTRate", out var sgstr) && sgstr.ValueKind == JsonValueKind.Number) pr.GST.SGSTRate = sgstr.GetDecimal();
                                if (gstProp.TryGetProperty("TaxableAmount", out var txa) && txa.ValueKind == JsonValueKind.Number) pr.GST.TaxableAmount = txa.GetDecimal();
                            }
                        }

                        resDto.HotelRoomsDetails.Add(rmDto);
                    }
                }

                using var scope = _serviceProvider.CreateScope();
                var markupService = scope.ServiceProvider.GetRequiredService<IHotelMarkupService>();
                var dbContext = scope.ServiceProvider.GetRequiredService<Data.AppDbContext>();

                if (markupService != null)
                {
                    decimal totalBaseFare = 0m;
                    foreach (var rm in resDto.HotelRoomsDetails)
                    {
                        if (rm.Price != null)
                        {
                            if (rm.SupplierPricing != null)
                            {
                                if (rm.Price.Tax == 0m && rm.SupplierPricing.Taxes > 0m) rm.Price.Tax = rm.SupplierPricing.Taxes + rm.SupplierPricing.ManagementFeeTax;
                                if (rm.Price.TotalGSTAmount == 0m && rm.Price.Tax > 0m) rm.Price.TotalGSTAmount = rm.Price.Tax;
                                if (rm.Price.RoomPrice == 0m && rm.SupplierPricing.BasePrice > 0m) rm.Price.RoomPrice = rm.SupplierPricing.BasePrice;
                            }
                            await ApplyMarkupAndGstAsync(markupService, rm.Price, null, resolvedHotelCode, "B2C");
                            rm.OfferedPrice = rm.Price.OfferedPrice;
                            rm.B2CBasePrice = rm.Price.B2CBasePrice;
                            rm.B2CTotalPrice = rm.Price.B2CTotalPrice;

                            // Securely save the HotelBlockedPrice to DB
                            var blockedPrice = new PickNBook.Api.Models.Entities.HotelBlockedPrice
                            {
                                ResultIndex = request.ResultIndex,
                                HotelCode = resolvedHotelCode,
                                TraceId = request.TraceId.ToString(),
                                OfferedPrice = rm.Price.OfferedPrice,
                                Tax = rm.Price.Tax,
                                TaxableAmount = (rm.Price.GST != null && rm.Price.GST.TaxableAmount > 0) ? rm.Price.GST.TaxableAmount : (rm.Price.RoomPrice > 0 ? rm.Price.RoomPrice : rm.Price.OfferedPrice),
                                TotalGSTAmount = rm.Price.TotalGSTAmount > 0 ? rm.Price.TotalGSTAmount : (rm.Price.GST != null ? (rm.Price.GST.CGSTAmount + rm.Price.GST.SGSTAmount + rm.Price.GST.IGSTAmount) : 0m),
                                MarkupAmount = rm.Price.AgentMarkUp,
                                DiscountAmount = rm.Price.Discount,
                                GrandTotal = rm.Price.B2CTotalPrice,
                                CancellationPolicyJson = rm.CancellationPolicies != null && rm.CancellationPolicies.Count > 0 
                                    ? JsonSerializer.Serialize(rm.CancellationPolicies) 
                                    : null,
                                LastCancellationDate = DateTime.TryParse(rm.LastCancellationDate, out var parsedLcd) ? IndiaTimeHelper.ToUtcFromIst(parsedLcd) : null,
                                CreatedAt = DateTime.UtcNow
                            };
                            
                            dbContext.HotelBlockedPrices.Add(blockedPrice);
                        }
                    }
                    
                    try
                    {
                        await dbContext.SaveChangesAsync();
                    }
                    catch (Exception dbEx)
                    {
                        _logger?.LogError(dbEx, "Failed to persist HotelBlockedPrice record for ResultIndex {ResultIndex}, HotelCode {HotelCode}", request.ResultIndex, resolvedHotelCode);
                    }
                }
                
                if (responseDto.BlockRoomResult != null && responseDto.BlockRoomResult.Error.ErrorCode == 0)
                {
                    _cache.Set($"block_{request.ResultIndex}", responseDto, TimeSpan.FromMinutes(30));
                }

                return responseDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }

        public async Task<PickNBookBookRoomResponseDto> BookRoomAsync(HotelBookRequestDto request)
        {
            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            if (request.TraceId <= 0 || string.IsNullOrWhiteSpace(request.ResultIndex))
            {
                var errDto = new PickNBookBookRoomResponseDto();
                errDto.BookResult.Error.ErrorCode = 1;
                errDto.BookResult.Error.ErrorMessage = "TraceId and ResultIndex are required for booking.";
                return errDto;
            }

            var rooms = request.HotelRoomsDetails;
            if ((rooms == null || rooms.Count == 0) && (!string.IsNullOrWhiteSpace(request.GuestName) || !string.IsNullOrWhiteSpace(request.GuestEmail)))
            {
                var nameParts = (request.GuestName ?? "Guest User").Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                string fName = nameParts.Length > 0 ? nameParts[0] : "Guest";
                string lName = nameParts.Length > 1 ? nameParts[1] : "User";

                rooms = new List<BookRoomDetailItemDto>
                {
                    new BookRoomDetailItemDto
                    {
                        HotelPassenger = new List<HotelPassengerDto>
                        {
                            new HotelPassengerDto
                            {
                                Title = "Mr",
                                FirstName = fName,
                                LastName = lName,
                                Email = request.GuestEmail ?? "",
                                Phoneno = request.GuestPhone ?? "",
                                PAN = string.IsNullOrWhiteSpace(request.PAN) ? string.Empty : request.PAN.Trim().ToUpperInvariant(),
                                LeadPassenger = true,
                                PaxType = "1"
                            }
                        }
                    }
                };
            }

            static string Trunc(string? val, int maxLen)
            {
                if (string.IsNullOrWhiteSpace(val)) return string.Empty;
                var trimmed = val.Trim();
                return trimmed.Length > maxLen ? trimmed.Substring(0, maxLen) : trimmed;
            }

            var supplierReq = new SrdvSupplierBookRequest
            {
                TraceId = request.TraceId,
                ResultIndex = request.ResultIndex?.Trim() ?? string.Empty,
                ClientReferenceNo = Trunc(request.ClientReferenceNo, 200),
                HotelRoomsDetails = (rooms ?? new List<BookRoomDetailItemDto>())
                    .Take(9)
                    .Select(r => new SrdvSupplierBookRoomDto
                    {
                        HotelPassenger = (r.HotelPassenger ?? new List<HotelPassengerDto>())
                            .Take(12)
                            .Select(p => new SrdvSupplierBookPassengerDto
                            {
                                Title = Trunc(NormalizeTitle(p.Title), 20),
                                FirstName = Trunc(p.FirstName, 100),
                                MiddleName = Trunc(p.MiddleName, 100),
                                LastName = Trunc(p.LastName, 100),
                                Phoneno = Trunc(p.Phoneno, 30),
                                Email = Trunc(p.Email, 254),
                                PaxType = Trunc(p.PaxType, 10),
                                Age = p.Age,
                                LeadPassenger = p.LeadPassenger,
                                PAN = string.IsNullOrWhiteSpace(p.PAN) ? string.Empty : Trunc(p.PAN.Trim().ToUpperInvariant(), 30),
                                PassportNo = Trunc(p.PassportNo, 50),
                                PassportExpDate = Trunc(p.PassportExpDate, 20),
                                PassportIssueCountry = Trunc(p.PassportIssueCountry, 100),
                                GSTNumber = Trunc(p.GSTNumber, 30),
                                GSTCompanyName = Trunc(p.GSTCompanyName, 200),
                                GSTCompanyAddress = Trunc(p.GSTCompanyAddress, 500),
                                GSTCompanyEmail = Trunc(p.GSTCompanyEmail, 254),
                                GSTCompanyContactNumber = Trunc(p.GSTCompanyContactNumber, 30)
                            }).ToList()
                    }).ToList()
            };

            JsonDocument? jsonDoc = null;
            try
            {
                var bookUrl = $"{_settings.HotelBaseUrl.TrimEnd('/')}/Book";
                var jsonStr = JsonSerializer.Serialize(supplierReq);
                _logger?.LogInformation("[SUPPLIER-DEBUG] Outbound Book to {Url}:\n{Payload}", bookUrl, jsonStr);

                var httpRes = await _httpClient.PostAsJsonAsync(bookUrl, supplierReq);
                var contentStream = await httpRes.Content.ReadAsStreamAsync();
                jsonDoc = await JsonDocument.ParseAsync(contentStream);
                var root = jsonDoc.RootElement;

                var responseDto = new PickNBookBookRoomResponseDto();
                var resDto = responseDto.BookResult;

                var target = root.TryGetProperty("BookResult", out var brProp) && brProp.ValueKind == JsonValueKind.Object ? brProp : root;

                // Extract TraceId
                if (target.TryGetProperty("TraceId", out var tidProp))
                {
                    if (tidProp.ValueKind == JsonValueKind.Number) resDto.TraceId = tidProp.GetInt64();
                    else if (tidProp.ValueKind == JsonValueKind.String && long.TryParse(tidProp.GetString(), out var ptid)) resDto.TraceId = ptid;
                }
                if (!resDto.TraceId.HasValue || resDto.TraceId.Value <= 0)
                {
                    resDto.TraceId = request.TraceId;
                }

                // Extract BookingId & BookingRefNo (published beside Error block on failure with created booking row)
                if (target.TryGetProperty("BookingId", out var bidProp) && bidProp.ValueKind == JsonValueKind.Number)
                    resDto.BookingId = bidProp.GetInt32();
                if (target.TryGetProperty("BookingRefNo", out var brnProp) && !string.IsNullOrWhiteSpace(brnProp.GetString()))
                    resDto.BookingRefNo = brnProp.GetString()!;
                else
                    resDto.BookingRefNo = resDto.BookingId?.ToString() ?? string.Empty;

                // Check Error
                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    if (errProp.TryGetProperty("ErrorCode", out var ec))
                    {
                        if (ec.ValueKind == JsonValueKind.Number) resDto.Error.ErrorCode = ec.GetInt32();
                        else if (ec.ValueKind == JsonValueKind.String && int.TryParse(ec.GetString(), out int parsedCode)) resDto.Error.ErrorCode = parsedCode;
                    }
                    if (errProp.TryGetProperty("ErrorMessage", out var em)) resDto.Error.ErrorMessage = em.GetString() ?? "";
                }

                // Status & HotelBookingStatus: 1 / Confirmed, 3 / Pending, 0 / BookFailed
                if (target.TryGetProperty("ResponseStatus", out var rsProp) && rsProp.ValueKind == JsonValueKind.Number)
                    resDto.ResponseStatus = rsProp.GetInt32();

                int parsedStatus = -1;
                if (target.TryGetProperty("Status", out var stProp))
                {
                    if (stProp.ValueKind == JsonValueKind.Number) parsedStatus = stProp.GetInt32();
                    else if (stProp.ValueKind == JsonValueKind.String)
                    {
                        var stStr = stProp.GetString();
                        if (string.Equals(stStr, "Confirmed", StringComparison.OrdinalIgnoreCase)) parsedStatus = 1;
                        else if (string.Equals(stStr, "Pending", StringComparison.OrdinalIgnoreCase)) parsedStatus = 3;
                        else if (string.Equals(stStr, "BookFailed", StringComparison.OrdinalIgnoreCase)) parsedStatus = 0;
                        else if (int.TryParse(stStr, out var numSt)) parsedStatus = numSt;
                    }
                }

                if (parsedStatus < 0)
                {
                    parsedStatus = resDto.ResponseStatus switch
                    {
                        1 => 1,
                        3 => 3,
                        0 => 0,
                        _ => resDto.Error.ErrorCode == 0 ? 1 : 0
                    };
                }
                resDto.Status = parsedStatus;

                if (target.TryGetProperty("HotelBookingStatus", out var hbsProp) && !string.IsNullOrWhiteSpace(hbsProp.GetString()))
                {
                    resDto.HotelBookingStatus = hbsProp.GetString()!;
                }
                else
                {
                    resDto.HotelBookingStatus = resDto.Status switch
                    {
                        1 => "Confirmed",
                        3 => "Pending",
                        _ => "BookFailed"
                    };
                }

                // SupplierBookingStatus
                if (target.TryGetProperty("SupplierBookingStatus", out var sbsProp) && !string.IsNullOrWhiteSpace(sbsProp.GetString()))
                {
                    resDto.SupplierBookingStatus = sbsProp.GetString()!;
                }
                else
                {
                    resDto.SupplierBookingStatus = resDto.Status == 1 ? "Success" : (resDto.Status == 3 ? "Pending" : "Failed");
                }

                // Policy & Price flags
                if (target.TryGetProperty("IsPriceChanged", out var ipc) && (ipc.ValueKind == JsonValueKind.True || ipc.ValueKind == JsonValueKind.False))
                    resDto.IsPriceChanged = ipc.GetBoolean();
                if (target.TryGetProperty("IsCancellationPolicyChanged", out var icpc) && (icpc.ValueKind == JsonValueKind.True || icpc.ValueKind == JsonValueKind.False))
                    resDto.IsCancellationPolicyChanged = icpc.GetBoolean();

                if (target.TryGetProperty("VoucherStatus", out var vsProp) && (vsProp.ValueKind == JsonValueKind.True || vsProp.ValueKind == JsonValueKind.False))
                    resDto.VoucherStatus = vsProp.GetBoolean();
                if (target.TryGetProperty("ConfirmationNo", out var cnoProp))
                    resDto.ConfirmationNo = cnoProp.GetString() ?? "";
                if (target.TryGetProperty("InvoiceNumber", out var invProp))
                    resDto.InvoiceNumber = invProp.GetString() ?? "";
                if (resDto.Error?.ErrorCode == 7211 || (resDto.Error?.ErrorMessage?.Contains("outcome is not confirmed", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    _logger?.LogInformation("SRDV Book response returned unconfirmed outcome (Code {Code}: {Msg}). Querying BookingDetails for TraceId {TraceId}...",
                        resDto.Error.ErrorCode, resDto.Error.ErrorMessage, request.TraceId);
                    try
                    {
                        await Task.Delay(1500);
                        var details = await GetBookingDetailsAsync(request.TraceId);
                        if (details != null && (details.Success || details.Result != null || !string.IsNullOrEmpty(details.BookingStatus)))
                        {
                            var bStatus = details.Result?.BookingStatus ?? details.BookingStatus ?? string.Empty;
                            bool isConfirmed = string.Equals(bStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                                               string.Equals(bStatus, "CONFIRMED", StringComparison.OrdinalIgnoreCase);
                            bool isPending = string.Equals(bStatus, "PENDING", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(bStatus, "AWAITING", StringComparison.OrdinalIgnoreCase);

                            if (isConfirmed || isPending)
                            {
                                resDto.ResponseStatus = isConfirmed ? 1 : 3;
                                resDto.Status = isConfirmed ? 1 : 3;
                                resDto.HotelBookingStatus = isConfirmed ? "Confirmed" : "Pending";
                                resDto.SupplierBookingStatus = isConfirmed ? "Success" : "Pending";
                                resDto.Error.ErrorCode = 0;
                                resDto.Error.ErrorMessage = "";
                                if (resDto.BookingId <= 0 && details.Result?.BookingId > 0)
                                {
                                    resDto.BookingId = (int)details.Result.BookingId.Value;
                                }
                                if (!string.IsNullOrEmpty(details.Result?.ConfirmationNo))
                                {
                                    resDto.ConfirmationNo = details.Result.ConfirmationNo;
                                }
                            }
                        }
                    }
                    catch (Exception recEx)
                    {
                        _logger?.LogWarning(recEx, "BookingDetails reconciliation failed for TraceId {TraceId}.", request.TraceId);
                    }
                }

                return responseDto;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Exception during BookRoomAsync for TraceId {TraceId}, ResultIndex {ResultIndex}. Attempting recovery via BookingDetails.", request.TraceId, request.ResultIndex);

                // Rule 2: A booking is reported failed only when it is certain it failed; anything unresolved stays Pending.
                try
                {
                    var details = await GetBookingDetailsAsync(request.TraceId);
                    if (details != null && (details.Success || details.Result != null || !string.IsNullOrEmpty(details.BookingStatus)))
                    {
                        var bStatus = details.Result?.BookingStatus ?? details.BookingStatus ?? string.Empty;
                        var recoveryDto = new PickNBookBookRoomResponseDto();
                        var rResult = recoveryDto.BookResult;
                        rResult.TraceId = request.TraceId;
                        rResult.BookingRefNo = details.Result?.BookingReference ?? string.Empty;
                        rResult.ConfirmationNo = details.Result?.ConfirmationNo ?? string.Empty;
                        rResult.InvoiceNumber = string.Empty;
                        rResult.VoucherStatus = true;

                        bool isConfirmed = string.Equals(bStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(bStatus, "CONFIRMED", StringComparison.OrdinalIgnoreCase);
                        bool isPending = string.Equals(bStatus, "PENDING", StringComparison.OrdinalIgnoreCase);

                        rResult.ResponseStatus = isConfirmed ? 1 : (isPending ? 3 : 0);
                        rResult.Status = isConfirmed ? 1 : (isPending ? 3 : 0);
                        rResult.HotelBookingStatus = isConfirmed ? "Confirmed" : (isPending ? "Pending" : "BookFailed");
                        rResult.SupplierBookingStatus = isConfirmed ? "Success" : (isPending ? "Pending" : "Failed");
                        rResult.Error.ErrorCode = isConfirmed || isPending ? 0 : (details.Error?.ErrorCode ?? 1);
                        rResult.Error.ErrorMessage = isConfirmed || isPending ? string.Empty : (details.Error?.ErrorMessage ?? "Booking unresolved with supplier");
                        return recoveryDto;
                    }
                }
                catch (Exception recoveryEx)
                {
                    _logger?.LogWarning(recoveryEx, "BookingDetails recovery query failed for TraceId {TraceId}.", request.TraceId);
                }

                // If unresolved, answer Pending (Status = 3) per spec: "treat Pending as money committed, not as an error"
                var pendingDto = new PickNBookBookRoomResponseDto();
                pendingDto.BookResult.TraceId = request.TraceId;
                pendingDto.BookResult.ResponseStatus = 3;
                pendingDto.BookResult.Status = 3;
                pendingDto.BookResult.HotelBookingStatus = "Pending";
                pendingDto.BookResult.SupplierBookingStatus = "Pending";
                pendingDto.BookResult.Error.ErrorCode = 0;
                pendingDto.BookResult.Error.ErrorMessage = "Booking placed with supplier but confirmation is pending. Authoritative state will be settled via BookingDetails.";
                return pendingDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }


        public async Task<SendChangeResponseDto> CancelRoomAsync(HotelCancelRequestDto request)
        {
            if (!string.IsNullOrWhiteSpace(request.TraceId) && long.TryParse(request.TraceId, out var parsedTid) && parsedTid > 0)
            {
                var v8Res = await CancelBookingAsync(parsedTid, request.Remarks);
                return new SendChangeResponseDto
                {
                    Error = new HotelSearchErrorDto
                    {
                        ErrorCode = v8Res.Error?.ErrorCode ?? 0,
                        ErrorMessage = v8Res.Error?.ErrorMessage ?? ""
                    },
                    ResponseStatus = v8Res.ResponseStatus,
                    TraceId = v8Res.TraceId?.ToString() ?? request.TraceId,
                    SrdvType = v8Res.SrdvType ?? request.SrdvType ?? "MixAPI",
                    SrdvIndex = v8Res.SrdvIndex?.ToString() ?? request.SrdvIndex ?? "",
                    ChangeRequestId = v8Res.ChangeRequestId ?? 0,
                    ChangeRequestStatus = v8Res.ChangeRequestStatus ?? 1
                };
            }

            System.Text.Json.JsonDocument? jsonDoc = null;
            try
            {
                if (request.BookingId <= 0 || string.IsNullOrWhiteSpace(request.SrdvType) || string.IsNullOrWhiteSpace(request.SrdvIndex))
                {
                    var errDto = new SendChangeResponseDto();
                    errDto.Error.ErrorCode = 1;
                    errDto.Error.ErrorMessage = "Invalid cancellation request parameters.";
                    return errDto;
                }

                var payload = new
                {
                    BookingId = request.BookingId,
                    ChangeRequestId = request.ChangeRequestId > 0 ? request.ChangeRequestId : 0,
                    RequestType = request.RequestType <= 0 ? 4 : request.RequestType,
                    BookingMode = request.BookingMode <= 0 ? 5 : request.BookingMode,
                    Remarks = !string.IsNullOrWhiteSpace(request.Remarks) ? request.Remarks : "Hotel Cancellation Request",
                    SrdvType = request.SrdvType ?? "",
                    SrdvIndex = request.SrdvIndex ?? "",
                    EndUserIp = request.EndUserIp,
                    ClientId = _settings.ClientId,
                    UserName = _settings.UserName,
                    Password = _settings.Password,
                    TokenId = "",
                    TraceId = request.TraceId ?? ""
                };

                var httpRes = await _httpClient.PostAsJsonAsync($"{_settings.HotelBaseUrl}/Cancel", payload, new JsonSerializerOptions { PropertyNamingPolicy = null });
                if (!httpRes.IsSuccessStatusCode)
                {
                    var errDto = new SendChangeResponseDto();
                    errDto.Error.ErrorCode = (int)httpRes.StatusCode;
                    errDto.Error.ErrorMessage = $"SRDV API returned {httpRes.StatusCode}";
                    return errDto;
                }

                using var contentStrStream = await httpRes.Content.ReadAsStreamAsync();
            jsonDoc = await JsonDocument.ParseAsync(contentStrStream);
                var root = jsonDoc.RootElement;

                var resDto = new SendChangeResponseDto();
                
                if (root.TryGetProperty("Error", out var rootErrProp) && rootErrProp.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (rootErrProp.TryGetProperty("ErrorCode", out var ec))
                    {
                        resDto.Error.ErrorCode = ec.ValueKind == System.Text.Json.JsonValueKind.Number ? ec.GetInt32() : (int.TryParse(ec.GetString(), out var ev) ? ev : 0);
                    }
                    if (rootErrProp.TryGetProperty("ErrorMessage", out var em) && em.GetString() != null) resDto.Error.ErrorMessage = em.GetString()!;
                }

                if (resDto.Error.ErrorCode != 0)
                {
                    return resDto;
                }

                System.Text.Json.JsonElement target = root;
                if (root.TryGetProperty("SendChangeResponse", out var scr)) target = scr;
                else if (root.TryGetProperty("sendChangeResponse", out var scrl)) target = scrl;
                else if (root.TryGetProperty("CancelResult", out var cr)) target = cr;
                else if (root.TryGetProperty("cancelResult", out var crl)) target = crl;

                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (errProp.TryGetProperty("ErrorCode", out var ec))
                    {
                        resDto.Error.ErrorCode = ec.ValueKind == System.Text.Json.JsonValueKind.Number ? ec.GetInt32() : (int.TryParse(ec.GetString(), out var ev) ? ev : 0);
                    }
                    if (errProp.TryGetProperty("ErrorMessage", out var em)) resDto.Error.ErrorMessage = em.GetString() ?? "";
                }

                if (resDto.Error.ErrorCode != 0)
                {
                    return resDto;
                }

                if ((target.TryGetProperty("ResponseStatus", out var rsProp) || target.TryGetProperty("responseStatus", out rsProp)) && rsProp.ValueKind == System.Text.Json.JsonValueKind.Number) resDto.ResponseStatus = rsProp.GetInt32();
                if (target.TryGetProperty("SrdvType", out var stProp) || target.TryGetProperty("srdvType", out stProp)) resDto.SrdvType = stProp.GetString() ?? (request.SrdvType ?? "MixAPI");
                if (target.TryGetProperty("SrdvIndex", out var siProp) || target.TryGetProperty("srdvIndex", out siProp)) resDto.SrdvIndex = SafeGetString(target, "SrdvIndex", (request.SrdvIndex ?? ""));
                if (target.TryGetProperty("TraceId", out var tidProp) || target.TryGetProperty("traceId", out tidProp)) resDto.TraceId = tidProp.ValueKind == System.Text.Json.JsonValueKind.Number ? tidProp.GetRawText() : (tidProp.GetString() ?? request.TraceId);
                if ((target.TryGetProperty("ChangeRequestId", out var cridProp) || target.TryGetProperty("changeRequestId", out cridProp)) && cridProp.ValueKind == System.Text.Json.JsonValueKind.Number) resDto.ChangeRequestId = cridProp.GetInt32();
                if ((target.TryGetProperty("ChangeRequestStatus", out var crsProp) || target.TryGetProperty("changeRequestStatus", out crsProp)) && crsProp.ValueKind == System.Text.Json.JsonValueKind.Number) resDto.ChangeRequestStatus = crsProp.GetInt32();
                if ((target.TryGetProperty("RefundedAmount", out var refProp) || target.TryGetProperty("refundedAmount", out refProp)) && refProp.ValueKind == System.Text.Json.JsonValueKind.Number) resDto.RefundedAmount = refProp.GetDecimal();
                if ((target.TryGetProperty("CancellationCharge", out var canProp) || target.TryGetProperty("cancellationCharge", out canProp)) && canProp.ValueKind == System.Text.Json.JsonValueKind.Number) resDto.CancellationCharge = canProp.GetDecimal();
                return resDto;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Exception during CancelRoomAsync for BookingId {BookingId}.", request.BookingId);
                var errDto = new SendChangeResponseDto();
                errDto.Error.ErrorCode = 1;
                errDto.Error.ErrorMessage = $"Failed to cancel room on SRDV. Exception: {ex.Message}";
                return errDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }

        public async Task<BalanceResponseDto> GetBalanceAsync(BalanceRequestDto? request = null)
        {
            try
            {
                // Per SRDV v8 Spec: "This endpoint takes no request body. The account is taken from the Api-Token."
                var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                var url = $"{_settings.HotelBaseUrl.TrimEnd('/')}/Balance";
                var requestMessage = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = content
                };

                if (!string.IsNullOrEmpty(_settings.ApiToken))
                {
                    requestMessage.Headers.TryAddWithoutValidation("Api-Token", _settings.ApiToken);
                }

                var httpRes = await _httpClient.SendAsync(requestMessage);
                
                if (!httpRes.IsSuccessStatusCode)
                {
                    return new BalanceResponseDto { Error = new HotelSearchErrorDto { ErrorCode = (int)httpRes.StatusCode, ErrorMessage = $"HTTP Request Failed: {httpRes.ReasonPhrase}" } };
                }

                var resStr = await httpRes.Content.ReadAsStringAsync();
                var options = new System.Text.Json.JsonSerializerOptions 
                { 
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
                };
                var result = System.Text.Json.JsonSerializer.Deserialize<BalanceResponseDto>(resStr, options);
                if (result == null)
                {
                    return new BalanceResponseDto { Error = new HotelSearchErrorDto { ErrorCode = 1, ErrorMessage = "Deserialization Failed" } };
                }

                // Per SRDV v8 Spec: "The five money keys are present only when ErrorCode is 0."
                if (result.Error != null && result.Error.ErrorCode != 0)
                {
                    result.CurrencyCode = null;
                    result.Balance = null;
                    result.CreditLimit = null;
                    result.HeldAmount = null;
                    result.AvailableBalance = null;
                }

                return result;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error fetching Hotel Balance from supplier");
                return new BalanceResponseDto { Error = new HotelSearchErrorDto { ErrorCode = 500, ErrorMessage = ex.Message } };
            }
        }

        public async Task<BalanceLogResponseDto> GetBalanceLogAsync(BalanceLogRequestDto? request = null)
        {
            try
            {
                // Per SRDV v8 Spec: "This endpoint takes no request body. The account is taken from the Api-Token."
                var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                var url = $"{_settings.HotelBaseUrl.TrimEnd('/')}/BalanceLog";
                var requestMessage = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = content
                };

                if (!string.IsNullOrEmpty(_settings.ApiToken))
                {
                    requestMessage.Headers.TryAddWithoutValidation("Api-Token", _settings.ApiToken);
                }

                var httpRes = await _httpClient.SendAsync(requestMessage);
                
                if (!httpRes.IsSuccessStatusCode)
                {
                    return new BalanceLogResponseDto { Error = new HotelSearchErrorDto { ErrorCode = (int)httpRes.StatusCode, ErrorMessage = $"HTTP Request Failed: {httpRes.ReasonPhrase}" } };
                }

                var resStr = await httpRes.Content.ReadAsStringAsync();
                var options = new System.Text.Json.JsonSerializerOptions 
                { 
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
                };
                var result = System.Text.Json.JsonSerializer.Deserialize<BalanceLogResponseDto>(resStr, options);
                
                if (result != null)
                {
                    // Per SRDV v8 Spec: "Result is omitted entirely when there are no movements — not sent as an empty array."
                    if (result.Result != null && result.Result.Count == 0)
                    {
                        result.Result = null;
                    }
                    return result;
                }

                return new BalanceLogResponseDto { Error = new HotelSearchErrorDto { ErrorCode = 1, ErrorMessage = "Deserialization Failed" } };
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error fetching Hotel Balance Log from supplier");
                return new BalanceLogResponseDto { Error = new HotelSearchErrorDto { ErrorCode = 500, ErrorMessage = ex.Message } };
            }
        }

        public static (decimal CancellationCharges, decimal RefundAmount) EvaluateCancellationFee(HotelReservation booking)
        {
            if (booking == null) return (0m, 0m);

            var nowIst = IndiaTimeHelper.ToIst(DateTime.UtcNow);

            // 1. Free cancellation window check against LastCancellationDate
            if (booking.LastCancellationDate.HasValue)
            {
                var lastCancelIst = IndiaTimeHelper.ToIst(booking.LastCancellationDate.Value);
                if (nowIst <= lastCancelIst)
                {
                    return (0m, booking.Price);
                }
            }

            // 2. Dynamic policy tiers evaluation
            if (!string.IsNullOrWhiteSpace(booking.CancellationPolicyJson))
            {
                try
                {
                    var policies = JsonSerializer.Deserialize<List<HotelRoomCancellationPolicyDto>>(booking.CancellationPolicyJson);
                    if (policies != null && policies.Count > 0)
                    {
                        HotelRoomCancellationPolicyDto? matchingPolicy = null;
                        DateTime latestToDt = DateTime.MinValue;

                        foreach (var p in policies)
                        {
                            if (DateTime.TryParse(p.FromDate, out var fromDt))
                            {
                                if (DateTime.TryParse(p.ToDate, out var toDt))
                                {
                                    if (toDt > latestToDt) latestToDt = toDt;
                                    if (nowIst >= fromDt && nowIst <= toDt)
                                    {
                                        matchingPolicy = p;
                                        break;
                                    }
                                }
                                else if (nowIst >= fromDt)
                                {
                                    matchingPolicy = p;
                                }
                            }
                        }

                        // If past the latest policy tier window, 100% cancellation charge applies
                        if (matchingPolicy == null && latestToDt != DateTime.MinValue && nowIst > latestToDt)
                        {
                            return (booking.Price, 0m);
                        }

                        if (matchingPolicy == null)
                        {
                            matchingPolicy = policies.LastOrDefault();
                        }

                        if (matchingPolicy != null)
                        {
                            decimal penalty = 0m;
                            if (matchingPolicy.ChargeType == 1) // Percentage
                            {
                                penalty = booking.Price * (matchingPolicy.Charge / 100m);
                            }
                            else // Flat Amount
                            {
                                penalty = matchingPolicy.Charge;
                            }

                            penalty = Math.Min(booking.Price, Math.Max(0m, penalty));
                            penalty = decimal.Round(penalty, 2, MidpointRounding.AwayFromZero);
                            decimal refund = Math.Max(0m, booking.Price - penalty);

                            return (penalty, refund);
                        }
                    }
                }
                catch
                {
                    // Fallback on parse exception
                }
            }

            // 3. Fallback when policy JSON is missing or empty
            var checkInIst = IndiaTimeHelper.ToIst(booking.CheckInDate);
            var hoursToCheckIn = (checkInIst - nowIst).TotalHours;

            // If check-in already passed, non-refundable (100% cancellation charge)
            if (hoursToCheckIn <= 0)
            {
                return (booking.Price, 0m);
            }

            // If within 48 hours of check-in with no free policy, charge 100% supplier penalty
            if (hoursToCheckIn <= 48)
            {
                return (booking.Price, 0m);
            }

            // More than 48 hours before check-in with missing policy: allow free cancellation
            return (0m, booking.Price);
        }

        private static string NormalizeTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "Mr";
            var t = title.Trim().ToLowerInvariant();
            return t switch
            {
                "mrs" or "mrs." => "Mrs",
                "ms" or "ms." => "Ms",
                "miss" => "Miss",
                "master" or "mstr" => "Master",
                "dr" or "dr." => "Dr",
                _ => "Mr"
            };
        }

        private void ApplyMarkupAndGst(IHotelMarkupService markupService, List<HotelMarkupRule>? activeRules, HotelSearchPriceDto price, string? cityId, string? hotelCode, string userType)
        {
            if (price == null || markupService == null) return;

            decimal supplierBase = price.OfferedPrice > 0 ? price.OfferedPrice : (price.RoomPrice > 0 ? price.RoomPrice : 0);
            if (supplierBase == 0) return;

            decimal markup = markupService.CalculateMarkupFromRules(supplierBase, activeRules, cityId, hotelCode, userType);
            
            if (markup >= 0)
            {
                price.AgentMarkUp = markup;
                
                price.B2CTotalPrice = price.OfferedPrice + markup;
                decimal totalTax = price.TotalGSTAmount > 0m ? price.TotalGSTAmount : (price.Tax > 0m ? price.Tax : (price.GST != null ? (price.GST.CGSTAmount + price.GST.SGSTAmount + price.GST.IGSTAmount) : 0m));
                if (price.TotalGSTAmount == 0m && totalTax > 0m)
                {
                    price.TotalGSTAmount = totalTax;
                }
                price.B2CBasePrice = Math.Max(0m, price.B2CTotalPrice - totalTax);
                price.B2CFinalFare = price.B2CTotalPrice;
                price.OfferedPriceRoundedOff = decimal.Round(price.B2CTotalPrice, 0, MidpointRounding.AwayFromZero);
                price.PublishedPriceRoundedOff = decimal.Round(price.B2CTotalPrice, 0, MidpointRounding.AwayFromZero);
            }
        }

        private async Task ApplyMarkupAndGstAsync(IHotelMarkupService markupService, HotelSearchPriceDto price, string? cityId, string? hotelCode, string userType)
        {
            if (price == null || markupService == null) return;

            decimal supplierBase = price.OfferedPrice > 0 ? price.OfferedPrice : (price.RoomPrice > 0 ? price.RoomPrice : 0);
            if (supplierBase == 0) return;

            decimal markup = await markupService.CalculateMarkupAsync(supplierBase, cityId, hotelCode, userType);
            
            if (markup >= 0)
            {
                price.AgentMarkUp = markup;
                
                price.B2CTotalPrice = price.OfferedPrice + markup;
                decimal totalTax = price.TotalGSTAmount > 0m ? price.TotalGSTAmount : (price.Tax > 0m ? price.Tax : (price.GST != null ? (price.GST.CGSTAmount + price.GST.SGSTAmount + price.GST.IGSTAmount) : 0m));
                if (price.TotalGSTAmount == 0m && totalTax > 0m)
                {
                    price.TotalGSTAmount = totalTax;
                }
                price.B2CBasePrice = Math.Max(0m, price.B2CTotalPrice - totalTax);
                price.B2CFinalFare = price.B2CTotalPrice;
                price.OfferedPriceRoundedOff = decimal.Round(price.B2CTotalPrice, 0, MidpointRounding.AwayFromZero);
                price.PublishedPriceRoundedOff = decimal.Round(price.B2CTotalPrice, 0, MidpointRounding.AwayFromZero);
            }
        }
        public Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(HotelBookingDetailsRequestDto request)
        {
            if (request == null)
            {
                return Task.FromResult(new HotelBookingDetailsResponseDto
                {
                    Success = false,
                    Message = "Request cannot be null.",
                    Error = new HotelBookingDetailsErrorDto { ErrorCode = 1, ErrorMessage = "Request cannot be null." }
                });
            }
            return GetBookingDetailsAsync(request.TraceId);
        }

        public async Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(long traceId)
        {
            var dto = new HotelBookingDetailsResponseDto
            {
                TraceId = traceId
            };

            if (traceId <= 0)
            {
                dto.Success = false;
                dto.Message = "Invalid TraceId. TraceId must be a positive integer.";
                dto.Error = new HotelBookingDetailsErrorDto
                {
                    ErrorCode = 1,
                    ErrorMessage = "Invalid TraceId. TraceId must be a positive integer."
                };
                return dto;
            }

            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            var requestBody = new
            {
                TraceId = traceId
            };

            var url = $"{_settings.HotelBaseUrl.TrimEnd('/')}/BookingDetails";
            _logger?.LogInformation("[SRDV-HOTEL] Outbound BookingDetails to {Url} with TraceId {TraceId}", url, traceId);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.PostAsJsonAsync(url, requestBody);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "HTTP exception during Hotel BookingDetails for TraceId {TraceId}", traceId);
                dto.Success = false;
                dto.Message = $"HTTP Request Exception: {ex.Message}";
                dto.Error = new HotelBookingDetailsErrorDto
                {
                    ErrorCode = -1,
                    ErrorMessage = ex.Message
                };
                return dto;
            }

            var content = await response.Content.ReadAsStringAsync();
            _logger?.LogInformation("[SRDV-HOTEL] BookingDetails response for TraceId {TraceId}: Status {Status}, Content: {Content}", traceId, response.StatusCode, content);

            if (!response.IsSuccessStatusCode)
            {
                dto.Success = false;
                dto.Message = $"Supplier returned HTTP {(int)response.StatusCode}";
                dto.Error = new HotelBookingDetailsErrorDto
                {
                    ErrorCode = (int)response.StatusCode,
                    ErrorMessage = $"Supplier returned HTTP {(int)response.StatusCode}: {content}"
                };
                return dto;
            }

            JsonDocument? jsonDoc = null;
            try
            {
                jsonDoc = JsonDocument.Parse(content);
                var root = jsonDoc.RootElement;
                dto.RawResponse = root.Clone();

                // Target container: could be root, or wrapped under "BookingDetailResult", "BookingDetail", "BookingDetails", or "Result"
                var target = root;
                if (root.TryGetProperty("BookingDetailResult", out var bdrProp) && bdrProp.ValueKind == JsonValueKind.Object) target = bdrProp;
                else if (root.TryGetProperty("BookingDetail", out var bdProp) && bdProp.ValueKind == JsonValueKind.Object) target = bdProp;
                else if (root.TryGetProperty("Result", out var rProp) && rProp.ValueKind == JsonValueKind.Object) target = rProp;
                else if (root.TryGetProperty("BookingDetails", out var bdsProp) && bdsProp.ValueKind == JsonValueKind.Object) target = bdsProp;

                // Error extraction
                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    int errCode = 0;
                    string? errMsg = null;
                    if (errProp.TryGetProperty("ErrorCode", out var ec))
                    {
                        if (ec.ValueKind == JsonValueKind.Number) errCode = ec.GetInt32();
                        else if (ec.ValueKind == JsonValueKind.String && int.TryParse(ec.GetString(), out var parsedEc)) errCode = parsedEc;
                    }
                    if (errProp.TryGetProperty("ErrorMessage", out var em))
                    {
                        errMsg = em.GetString();
                    }

                    if (errCode != 0 || !string.IsNullOrWhiteSpace(errMsg))
                    {
                        dto.Error = new HotelBookingDetailsErrorDto
                        {
                            ErrorCode = errCode,
                            ErrorMessage = errMsg
                        };
                    }
                }

                // TraceId
                if (target.TryGetProperty("TraceId", out var tIdProp))
                {
                    if (tIdProp.ValueKind == JsonValueKind.Number) dto.TraceId = tIdProp.GetInt64();
                    else if (tIdProp.ValueKind == JsonValueKind.String && long.TryParse(tIdProp.GetString(), out var parsedTid)) dto.TraceId = parsedTid;
                }

                // Status fields
                if (target.TryGetProperty("BookingStatus", out var bsProp)) dto.BookingStatus = bsProp.GetString();
                else if (target.TryGetProperty("Status", out var stProp)) dto.BookingStatus = stProp.GetString();
                else if (target.TryGetProperty("HotelBookingStatus", out var hbsProp)) dto.BookingStatus = hbsProp.GetString();

                if (target.TryGetProperty("CancellationStatus", out var csProp)) dto.CancellationStatus = csProp.GetString();
                else if (target.TryGetProperty("CancelStatus", out var canProp)) dto.CancellationStatus = canProp.GetString();

                if (target.TryGetProperty("RefundStatus", out var rfProp)) dto.RefundStatus = rfProp.GetString();
                if (target.TryGetProperty("SupplierStatus", out var ssProp)) dto.SupplierStatus = ssProp.GetString();
                if (target.TryGetProperty("FailureReason", out var frProp)) dto.FailureReason = frProp.GetString();

                if (target.TryGetProperty("InvoiceAmount", out var invAmtProp))
                {
                    if (invAmtProp.ValueKind == JsonValueKind.Number) dto.InvoiceAmount = invAmtProp.GetDecimal();
                    else if (invAmtProp.ValueKind == JsonValueKind.String && decimal.TryParse(invAmtProp.GetString(), out var parsedInv)) dto.InvoiceAmount = parsedInv;
                }
                else if (target.TryGetProperty("TotalFare", out var tfProp))
                {
                    if (tfProp.ValueKind == JsonValueKind.Number) dto.InvoiceAmount = tfProp.GetDecimal();
                    else if (tfProp.ValueKind == JsonValueKind.String && decimal.TryParse(tfProp.GetString(), out var parsedTf)) dto.InvoiceAmount = parsedTf;
                }

                // Build Result DTO
                var resultDto = new HotelBookingDetailsResultDto
                {
                    Error = dto.Error,
                    TraceId = dto.TraceId,
                    BookingStatus = dto.BookingStatus,
                    CancellationStatus = dto.CancellationStatus,
                    RefundStatus = dto.RefundStatus,
                    InvoiceAmount = dto.InvoiceAmount,
                    SupplierStatus = dto.SupplierStatus,
                    FailureReason = dto.FailureReason
                };

                if (target.TryGetProperty("BookingId", out var bIdProp))
                {
                    if (bIdProp.ValueKind == JsonValueKind.Number) resultDto.BookingId = bIdProp.GetInt64();
                    else if (bIdProp.ValueKind == JsonValueKind.String && long.TryParse(bIdProp.GetString(), out var parsedBid)) resultDto.BookingId = parsedBid;
                    resultDto.BookingReference = bIdProp.ValueKind == JsonValueKind.Number ? bIdProp.GetRawText() : bIdProp.GetString();
                }

                if (target.TryGetProperty("ConfirmationNo", out var cNoProp)) resultDto.ConfirmationNo = cNoProp.GetString();
                else if (target.TryGetProperty("ConfirmationNumber", out var cNumProp)) resultDto.ConfirmationNo = cNumProp.GetString();

                if (target.TryGetProperty("BookingReference", out var bRefProp)) resultDto.BookingReference = bRefProp.GetString();
                else if (target.TryGetProperty("BookingRefNo", out var bRefNoProp)) resultDto.BookingReference = bRefNoProp.GetString();

                if (target.TryGetProperty("HotelCode", out var hcProp)) resultDto.HotelCode = hcProp.GetString();
                if (target.TryGetProperty("HotelName", out var hnProp)) resultDto.HotelName = hnProp.GetString();
                if (target.TryGetProperty("CheckInDate", out var cidProp)) resultDto.CheckInDate = cidProp.GetString();
                if (target.TryGetProperty("CheckOutDate", out var codProp)) resultDto.CheckOutDate = codProp.GetString();

                // Parse Rooms
                JsonElement roomsElement = default;
                bool hasRooms = false;
                if (target.TryGetProperty("Rooms", out var rmsProp) && rmsProp.ValueKind == JsonValueKind.Array)
                {
                    roomsElement = rmsProp;
                    hasRooms = true;
                }
                else if (target.TryGetProperty("HotelRoomsDetails", out var hrdProp) && hrdProp.ValueKind == JsonValueKind.Array)
                {
                    roomsElement = hrdProp;
                    hasRooms = true;
                }

                if (hasRooms)
                {
                    int defaultRoomIdx = 1;
                    foreach (var rm in roomsElement.EnumerateArray())
                    {
                        var roomItem = new HotelBookingDetailsRoomItemDto();
                        if (rm.TryGetProperty("RoomIndex", out var rIdxProp))
                        {
                            if (rIdxProp.ValueKind == JsonValueKind.Number) roomItem.RoomIndex = rIdxProp.GetInt32();
                            else if (rIdxProp.ValueKind == JsonValueKind.String && int.TryParse(rIdxProp.GetString(), out var pri)) roomItem.RoomIndex = pri;
                        }
                        else
                        {
                            roomItem.RoomIndex = defaultRoomIdx++;
                        }

                        if (rm.TryGetProperty("RoomStatus", out var rStatusProp)) roomItem.RoomStatus = rStatusProp.GetString();
                        if (rm.TryGetProperty("CancellationStatus", out var rCanProp)) roomItem.CancellationStatus = rCanProp.GetString();
                        else if (rm.TryGetProperty("CancelStatus", out var rCsProp)) roomItem.CancellationStatus = rCsProp.GetString();

                        if (rm.TryGetProperty("RoomTypeName", out var rtnProp)) roomItem.RoomTypeName = rtnProp.GetString();
                        else if (rm.TryGetProperty("RoomType", out var rtProp)) roomItem.RoomTypeName = rtProp.GetString();
                        if (rm.TryGetProperty("RoomTypeCode", out var rtcProp)) roomItem.RoomTypeCode = rtcProp.GetString();
                        if (rm.TryGetProperty("OptionId", out var optProp)) roomItem.OptionId = optProp.GetString();
                        
                        if (rm.TryGetProperty("TotalFare", out var fareProp))
                        {
                            if (fareProp.ValueKind == JsonValueKind.Number) roomItem.TotalFare = fareProp.GetDecimal();
                            else if (fareProp.ValueKind == JsonValueKind.String && decimal.TryParse(fareProp.GetString(), out var pf)) roomItem.TotalFare = pf;
                        }
                        else if (rm.TryGetProperty("Price", out var pObjProp) && pObjProp.ValueKind == JsonValueKind.Object)
                        {
                            if (pObjProp.TryGetProperty("OfferedPrice", out var op))
                            {
                                if (op.ValueKind == JsonValueKind.Number) roomItem.TotalFare = op.GetDecimal();
                                else if (op.ValueKind == JsonValueKind.String && decimal.TryParse(op.GetString(), out var pop)) roomItem.TotalFare = pop;
                            }
                        }

                        // Passengers
                        JsonElement paxElement = default;
                        bool hasPax = false;
                        if (rm.TryGetProperty("Passengers", out var pProp) && pProp.ValueKind == JsonValueKind.Array)
                        {
                            paxElement = pProp;
                            hasPax = true;
                        }
                        else if (rm.TryGetProperty("HotelPassenger", out var hpProp) && hpProp.ValueKind == JsonValueKind.Array)
                        {
                            paxElement = hpProp;
                            hasPax = true;
                        }

                        if (hasPax)
                        {
                            foreach (var px in paxElement.EnumerateArray())
                            {
                                var paxDto = new HotelPassengerDto();
                                if (px.TryGetProperty("Title", out var tProp)) paxDto.Title = tProp.GetString() ?? "Mr";
                                if (px.TryGetProperty("FirstName", out var fnProp)) paxDto.FirstName = fnProp.GetString() ?? "";
                                if (px.TryGetProperty("MiddleName", out var mnProp)) paxDto.MiddleName = mnProp.GetString();
                                if (px.TryGetProperty("LastName", out var lnProp)) paxDto.LastName = lnProp.GetString() ?? "";
                                if (px.TryGetProperty("Email", out var emProp)) paxDto.Email = emProp.GetString() ?? "";
                                if (px.TryGetProperty("Phoneno", out var phProp)) paxDto.Phoneno = phProp.GetString() ?? "";
                                if (px.TryGetProperty("PAN", out var panProp)) paxDto.PAN = panProp.GetString();
                                if (px.TryGetProperty("PaxType", out var ptProp)) paxDto.PaxType = ptProp.GetString() ?? "1";
                                if (px.TryGetProperty("Age", out var aProp) && aProp.ValueKind == JsonValueKind.Number) paxDto.Age = aProp.GetInt32();
                                if (px.TryGetProperty("LeadPassenger", out var lpProp) && (lpProp.ValueKind == JsonValueKind.True || lpProp.ValueKind == JsonValueKind.False)) paxDto.LeadPassenger = lpProp.GetBoolean();
                                roomItem.Passengers.Add(paxDto);
                            }
                        }

                        resultDto.Rooms.Add(roomItem);
                    }
                }

                dto.Result = resultDto;
                dto.BookingDetailResult = resultDto;
                dto.Success = dto.Error == null || dto.Error.ErrorCode == 0;
                dto.Message = dto.Success ? "Booking details retrieved successfully." : dto.Error?.ErrorMessage;

                // Synchronize local database HotelReservation record
                if (dto.Success && dto.TraceId > 0)
                {
                    try
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var dbContext = scope.ServiceProvider.GetRequiredService<Data.AppDbContext>();
                        var traceIdStr = dto.TraceId.ToString();
                        var reservation = await dbContext.HotelReservations
                            .FirstOrDefaultAsync(r => r.TraceId == traceIdStr);

                        if (reservation != null)
                        {
                            var statusUpper = (dto.BookingStatus ?? "").ToUpperInvariant();
                            var cancelUpper = (dto.CancellationStatus ?? "").ToUpperInvariant();

                            if (cancelUpper == "FULLY_CANCELLED")
                            {
                                reservation.Status = "Cancelled";
                                reservation.CancelledAt = DateTime.UtcNow;
                                if (!string.IsNullOrWhiteSpace(dto.FailureReason))
                                    reservation.CancellationReason = dto.FailureReason;
                            }
                            else if (cancelUpper == "PARTIALLY_CANCELLED")
                            {
                                reservation.Status = "PartiallyCancelled";
                                if (!string.IsNullOrWhiteSpace(dto.FailureReason))
                                    reservation.CancellationReason = dto.FailureReason;
                            }
                            else if (statusUpper == "SUCCESS")
                            {
                                // Do not overwrite if cancellation is in-progress (ChangeRequestStatus 1)
                                if (reservation.Status != "CancellationPending")
                                {
                                    reservation.Status = "Confirmed";
                                }
                            }
                            else if (statusUpper == "FAILED")
                            {
                                reservation.Status = "Failed";
                                if (!string.IsNullOrWhiteSpace(dto.FailureReason))
                                    reservation.CancellationReason = dto.FailureReason;
                            }
                            else if (statusUpper == "CANCELLED")
                            {
                                reservation.Status = "Cancelled";
                                reservation.CancelledAt = DateTime.UtcNow;
                            }
                            else if (statusUpper == "PENDING")
                            {
                                reservation.Status = "Pending";
                            }
                            else if (statusUpper == "MANUAL_CHECK_REQUIRED")
                            {
                                reservation.Status = "ManualCheckRequired";
                            }

                            if (!string.IsNullOrWhiteSpace(resultDto.ConfirmationNo) && string.IsNullOrWhiteSpace(reservation.ConfirmationNo))
                            {
                                reservation.ConfirmationNo = resultDto.ConfirmationNo;
                            }

                            if (!string.IsNullOrWhiteSpace(resultDto.BookingReference) && string.IsNullOrWhiteSpace(reservation.ProviderBookingId))
                            {
                                reservation.ProviderBookingId = resultDto.BookingReference;
                                reservation.SrdvBookingId = resultDto.BookingReference;
                            }

                            reservation.UpdatedAt = DateTime.UtcNow;
                            await dbContext.SaveChangesAsync();
                            _logger?.LogInformation("Synchronized HotelReservation ID {Id} for TraceId {TraceId} to status {Status}", reservation.Id, traceIdStr, reservation.Status);
                        }
                    }
                    catch (Exception dbEx)
                    {
                        _logger?.LogWarning(dbEx, "Failed to synchronize local HotelReservation for TraceId {TraceId}", dto.TraceId);
                    }
                }

                return dto;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to parse BookingDetails response for TraceId {TraceId}", traceId);
                dto.Success = false;
                dto.Message = $"Failed to parse BookingDetails response: {ex.Message}";
                dto.Error = new HotelBookingDetailsErrorDto
                {
                    ErrorCode = -1,
                    ErrorMessage = ex.Message
                };
                return dto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }

        public Task<HotelCancelResponseDto> CancelBookingAsync(HotelCancelBookingRequestDto request)
        {
            if (request == null)
            {
                return Task.FromResult(new HotelCancelResponseDto
                {
                    ResponseStatus = 0,
                    Error = new HotelCancelErrorDto { ErrorCode = 1, ErrorMessage = "Request cannot be null." }
                });
            }
            return CancelBookingAsync(request.TraceId, request.Remarks);
        }

        public async Task<HotelCancelResponseDto> CancelBookingAsync(long traceId, string remarks)
        {
            var resDto = new HotelCancelResponseDto
            {
                TraceId = traceId
            };

            if (traceId <= 0)
            {
                resDto.ResponseStatus = 0;
                resDto.Error = new HotelCancelErrorDto
                {
                    ErrorCode = 1,
                    ErrorMessage = "TraceId is required and must be a positive integer."
                };
                return resDto;
            }

            var cleanRemarks = !string.IsNullOrWhiteSpace(remarks) ? remarks.Trim() : "Cancellation requested by guest";
            if (cleanRemarks.Length > 2000)
            {
                cleanRemarks = cleanRemarks.Substring(0, 2000);
            }

            if (!string.IsNullOrEmpty(_settings.ApiToken))
            {
                _httpClient.DefaultRequestHeaders.Remove("Api-Token");
                _httpClient.DefaultRequestHeaders.Add("Api-Token", _settings.ApiToken);
            }

            var supplierReq = new SrdvSupplierHotelCancelRequest
            {
                TraceId = traceId,
                Remarks = cleanRemarks
            };

            var url = $"{_settings.HotelBaseUrl.TrimEnd('/')}/Cancel";
            _logger?.LogInformation("[SRDV-HOTEL] Outbound Cancel to {Url} with TraceId {TraceId}, Remarks: {Remarks}", url, traceId, cleanRemarks);

            HttpResponseMessage httpRes;
            try
            {
                httpRes = await _httpClient.PostAsJsonAsync(url, supplierReq);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "HTTP Request Exception during Cancel for TraceId {TraceId}. Attempting recovery via BookingDetails.", traceId);

                // Authoritative in-progress rule: never report cancellation as failed while in progress
                try
                {
                    var details = await GetBookingDetailsAsync(traceId);
                    if (details != null && (details.Success || details.Result != null || !string.IsNullOrEmpty(details.BookingStatus)))
                    {
                        var bStatus = details.Result?.BookingStatus ?? details.BookingStatus ?? string.Empty;
                        var cStatus = details.Result?.CancellationStatus ?? details.CancellationStatus ?? string.Empty;
                        if (string.Equals(bStatus, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(bStatus, "CancellationPending", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(bStatus, "Pending", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cStatus, "FULLY_CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cStatus, "PARTIALLY_CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                        {
                            resDto.ResponseStatus = 1;
                            resDto.Error = new HotelCancelErrorDto { ErrorCode = 0, ErrorMessage = "" };
                            resDto.ChangeRequestStatus = 1;
                            return resDto;
                        }
                    }
                }
                catch (Exception recEx)
                {
                    _logger?.LogWarning(recEx, "BookingDetails check failed during Cancel recovery for TraceId {TraceId}", traceId);
                }

                resDto.ResponseStatus = 0;
                resDto.Error = new HotelCancelErrorDto
                {
                    ErrorCode = -1,
                    ErrorMessage = $"HTTP Request Exception: {ex.Message}"
                };
                return resDto;
            }

            var content = await httpRes.Content.ReadAsStringAsync();
            _logger?.LogInformation("[SRDV-HOTEL] Cancel response for TraceId {TraceId}: Status {Status}, Content: {Content}", traceId, httpRes.StatusCode, content);

            if (!httpRes.IsSuccessStatusCode)
            {
                resDto.ResponseStatus = (int)httpRes.StatusCode;
                resDto.Error = new HotelCancelErrorDto
                {
                    ErrorCode = (int)httpRes.StatusCode,
                    ErrorMessage = $"Supplier returned HTTP {(int)httpRes.StatusCode}: {content}"
                };
                return resDto;
            }

            JsonDocument? jsonDoc = null;
            try
            {
                jsonDoc = JsonDocument.Parse(content);
                var root = jsonDoc.RootElement;

                var target = root;
                if (root.TryGetProperty("CancelResult", out var cr) && cr.ValueKind == JsonValueKind.Object) target = cr;
                else if (root.TryGetProperty("SendChangeResponse", out var scr) && scr.ValueKind == JsonValueKind.Object) target = scr;

                // Error
                if (target.TryGetProperty("Error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                {
                    if (errProp.TryGetProperty("ErrorCode", out var ec))
                    {
                        if (ec.ValueKind == JsonValueKind.Number) resDto.Error.ErrorCode = ec.GetInt32();
                        else if (ec.ValueKind == JsonValueKind.String && int.TryParse(ec.GetString(), out var pec)) resDto.Error.ErrorCode = pec;
                    }
                    if (errProp.TryGetProperty("ErrorMessage", out var em))
                    {
                        resDto.Error.ErrorMessage = em.GetString() ?? "";
                    }
                }

                // ResponseStatus
                if (target.TryGetProperty("ResponseStatus", out var rsProp))
                {
                    if (rsProp.ValueKind == JsonValueKind.Number) resDto.ResponseStatus = rsProp.GetInt32();
                    else if (rsProp.ValueKind == JsonValueKind.String && int.TryParse(rsProp.GetString(), out var prs)) resDto.ResponseStatus = prs;
                }

                // TraceId
                if (target.TryGetProperty("TraceId", out var tidProp))
                {
                    if (tidProp.ValueKind == JsonValueKind.Number) resDto.TraceId = tidProp.GetInt64();
                    else if (tidProp.ValueKind == JsonValueKind.String && long.TryParse(tidProp.GetString(), out var ptid)) resDto.TraceId = ptid;
                }

                // SrdvType
                if (target.TryGetProperty("SrdvType", out var stProp)) resDto.SrdvType = stProp.GetString();

                // SrdvIndex
                if (target.TryGetProperty("SrdvIndex", out var siProp))
                {
                    if (siProp.ValueKind == JsonValueKind.Number) resDto.SrdvIndex = siProp.GetInt64();
                    else if (siProp.ValueKind == JsonValueKind.String && long.TryParse(siProp.GetString(), out var psi)) resDto.SrdvIndex = psi;
                }

                // ChangeRequestId
                if (target.TryGetProperty("ChangeRequestId", out var criProp))
                {
                    if (criProp.ValueKind == JsonValueKind.Number) resDto.ChangeRequestId = criProp.GetInt32();
                    else if (criProp.ValueKind == JsonValueKind.String && int.TryParse(criProp.GetString(), out var pcri)) resDto.ChangeRequestId = pcri;
                }

                // ChangeRequestStatus
                if (target.TryGetProperty("ChangeRequestStatus", out var crsProp))
                {
                    if (crsProp.ValueKind == JsonValueKind.Number) resDto.ChangeRequestStatus = crsProp.GetInt32();
                    else if (crsProp.ValueKind == JsonValueKind.String && int.TryParse(crsProp.GetString(), out var pcrs)) resDto.ChangeRequestStatus = pcrs;
                }

                // If supplier acknowledged, sync local DB HotelReservation
                bool isAcknowledged = resDto.Error.ErrorCode == 0 && (resDto.ResponseStatus == 1 || (resDto.ChangeRequestId.HasValue && resDto.ChangeRequestId.Value > 0));
                if (isAcknowledged)
                {
                    try
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var dbContext = scope.ServiceProvider.GetRequiredService<Data.AppDbContext>();
                        var traceIdStr = traceId.ToString();
                        var reservation = await dbContext.HotelReservations
                            .FirstOrDefaultAsync(r => r.TraceId == traceIdStr);

                        if (reservation != null)
                        {
                            if (resDto.ChangeRequestStatus == 3)
                            {
                                reservation.Status = "Cancelled";
                                reservation.CancelledAt = DateTime.UtcNow;
                            }
                            else if (resDto.ChangeRequestStatus == 4)
                            {
                                // Rejected: booking stays live
                                _logger?.LogInformation("Hotel cancel request for TraceId {TraceId} was rejected by supplier. Booking remains live.", traceIdStr);
                            }
                            else
                            {
                                // 1 (Pending) or acknowledged default
                                reservation.Status = "CancellationPending";
                                reservation.CancelledAt = DateTime.UtcNow;
                            }

                            reservation.CancellationReason = cleanRemarks;
                            reservation.UpdatedAt = DateTime.UtcNow;

                            await dbContext.SaveChangesAsync();
                            _logger?.LogInformation("Updated HotelReservation ID {Id} for TraceId {TraceId} to status {Status}.", reservation.Id, traceIdStr, reservation.Status);
                        }
                    }
                    catch (Exception dbEx)
                    {
                        _logger?.LogWarning(dbEx, "Failed to update local HotelReservation status on cancel for TraceId {TraceId}", traceId);
                    }
                }

                return resDto;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to parse Cancel response for TraceId {TraceId}", traceId);
                resDto.ResponseStatus = 0;
                resDto.Error = new HotelCancelErrorDto
                {
                    ErrorCode = -1,
                    ErrorMessage = $"Failed to parse Cancel response: {ex.Message}"
                };
                return resDto;
            }
            finally
            {
                jsonDoc?.Dispose();
            }
        }

        private static string SafeGetString(JsonElement elem, string propName, string defaultVal = "")
        {
            if (elem.TryGetProperty(propName, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number) return p.GetRawText();
                if (p.ValueKind == JsonValueKind.String) return p.GetString() ?? defaultVal;
                if (p.ValueKind == JsonValueKind.True) return "true";
                if (p.ValueKind == JsonValueKind.False) return "false";
            }
            return defaultVal;
        }

        private static decimal SafeGetDecimal(JsonElement elem, string propName, decimal defaultVal = 0m)
        {
            if (elem.TryGetProperty(propName, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number) return p.GetDecimal();
                if (p.ValueKind == JsonValueKind.String && decimal.TryParse(p.GetString(), out var v)) return v;
            }
            return defaultVal;
        }

        private static int SafeGetInt(JsonElement elem, string propName, int defaultVal = 0)
        {
            if (elem.TryGetProperty(propName, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number) return p.GetInt32();
                if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var v)) return v;
            }
            return defaultVal;
        }

        private static bool SafeGetBool(JsonElement elem, string propName, bool defaultVal = false)
        {
            if (elem.TryGetProperty(propName, out var p))
            {
                if (p.ValueKind == JsonValueKind.True) return true;
                if (p.ValueKind == JsonValueKind.False) return false;
                if (p.ValueKind == JsonValueKind.String && bool.TryParse(p.GetString(), out var v)) return v;
            }
            return defaultVal;
        }

        private static SupplierPricingDto? ParseSupplierPricing(JsonElement sp)
        {
            if (sp.ValueKind != JsonValueKind.Object) return null;
            var dto = new SupplierPricingDto();
            dto.TotalPrice = SafeGetDecimal(sp, "TotalPrice");
            dto.BasePrice = SafeGetDecimal(sp, "BasePrice");
            dto.Discount = SafeGetDecimal(sp, "Discount");
            dto.Taxes = SafeGetDecimal(sp, "Taxes");
            dto.ManagementFee = SafeGetDecimal(sp, "ManagementFee");
            dto.ManagementFeeTax = SafeGetDecimal(sp, "ManagementFeeTax");
            dto.GSTClaimableAmount = SafeGetDecimal(sp, "GSTClaimableAmount");
            dto.Currency = SafeGetString(sp, "Currency", "INR");
            dto.Strikethrough = SafeGetDecimal(sp, "Strikethrough", SafeGetDecimal(sp, "StrikeThrough"));
            return dto;
        }

        private static CommercialDto? ParseCommercial(JsonElement comm)
        {
            if (comm.ValueKind != JsonValueKind.Object) return null;
            var dto = new CommercialDto();
            dto.Type = SafeGetString(comm, "Type", "NET");
            dto.Commission = SafeGetDecimal(comm, "Commission");
            return dto;
        }

        private static HotelCancellationDetailsDto? ParseCancellation(JsonElement canc)
        {
            if (canc.ValueKind != JsonValueKind.Object) return null;
            var dto = new HotelCancellationDetailsDto();
            dto.IsRefundable = SafeGetBool(canc, "IsRefundable");
            dto.IsRefundabilityKnown = SafeGetBool(canc, "IsRefundabilityKnown");
            dto.FreeCancellationUntil = SafeGetString(canc, "FreeCancellationUntil");
            if (canc.TryGetProperty("Penalties", out var penProp) && penProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in penProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        dto.Penalties.Add(new HotelCancellationPenaltyDto
                        {
                            From = SafeGetString(item, "From"),
                            To = SafeGetString(item, "To"),
                            Amount = SafeGetDecimal(item, "Amount")
                        });
                    }
                }
            }
            return dto;
        }

        private static HotelPricingSummaryDto? ParsePricingSummary(JsonElement ps)
        {
            if (ps.ValueKind != JsonValueKind.Object) return null;
            var dto = new HotelPricingSummaryDto();
            dto.IsAvailable = SafeGetBool(ps, "IsAvailable", true);
            dto.AvailableOptionsCount = SafeGetInt(ps, "AvailableOptionsCount");
            dto.MinimumPrice = SafeGetDecimal(ps, "MinimumPrice");
            dto.MaximumPrice = SafeGetDecimal(ps, "MaximumPrice");
            dto.MinimumBasePrice = SafeGetDecimal(ps, "MinimumBasePrice");
            dto.MaximumBasePrice = SafeGetDecimal(ps, "MaximumBasePrice");
            dto.MinimumTax = SafeGetDecimal(ps, "MinimumTax");
            dto.MaximumTax = SafeGetDecimal(ps, "MaximumTax");
            dto.MinimumDiscount = SafeGetDecimal(ps, "MinimumDiscount");
            dto.MaximumDiscount = SafeGetDecimal(ps, "MaximumDiscount");
            dto.MinimumManagementFee = SafeGetDecimal(ps, "MinimumManagementFee");
            dto.MaximumManagementFee = SafeGetDecimal(ps, "MaximumManagementFee");
            dto.MinimumManagementFeeTax = SafeGetDecimal(ps, "MinimumManagementFeeTax");
            dto.MaximumManagementFeeTax = SafeGetDecimal(ps, "MaximumManagementFeeTax");
            dto.MinimumStrikeThroughPrice = SafeGetDecimal(ps, "MinimumStrikeThroughPrice");
            dto.MaximumStrikeThroughPrice = SafeGetDecimal(ps, "MaximumStrikeThroughPrice");
            dto.MinimumGSTClaimableAmount = SafeGetDecimal(ps, "MinimumGSTClaimableAmount");
            dto.MaximumGSTClaimableAmount = SafeGetDecimal(ps, "MaximumGSTClaimableAmount");
            dto.RefundableOptionsCount = SafeGetInt(ps, "RefundableOptionsCount");
            dto.NonRefundableOptionsCount = SafeGetInt(ps, "NonRefundableOptionsCount");
            dto.RefundabilityUnknownOptionsCount = SafeGetInt(ps, "RefundabilityUnknownOptionsCount");
            dto.PANRequiredOptionsCount = SafeGetInt(ps, "PANRequiredOptionsCount");
            dto.PassportRequiredOptionsCount = SafeGetInt(ps, "PassportRequiredOptionsCount");
            dto.Currency = SafeGetString(ps, "Currency", "INR");

            if (ps.TryGetProperty("MealBasisOptions", out var mbProp) && mbProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var mb in mbProp.EnumerateArray())
                {
                    var s = mb.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) dto.MealBasisOptions.Add(s);
                }
            }

            if (ps.TryGetProperty("OptionTypes", out var otProp) && otProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var ot in otProp.EnumerateArray())
                {
                    var s = ot.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) dto.OptionTypes.Add(s);
                }
            }

            if (ps.TryGetProperty("GSTTypes", out var gstProp) && gstProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var gst in gstProp.EnumerateArray())
                {
                    var s = gst.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) dto.GSTTypes.Add(s);
                }
            }

            return dto;
        }
    }
}






