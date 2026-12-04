using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Models.Entities;
using PickNBook.Api.Services;
using PickNBook.Api.Services.Implementations.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Navigation;
using PickNBook.Api.Services.Interfaces;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Tests.Unit;

internal static class TravelAssistantTestHelper
{
    public static TravelAssistantSettings CreateDefaultSettings(bool enabled = true) => new()
    {
        Enabled = enabled,
        Model = "gemini-2.5-flash",
        FallbackModel = "gemini-2.5-flash-lite",
        ApiKey = "AIza.test-unit-key",
        ConversationExpiryMinutes = 60,
        MaxFunctionCallsPerTurn = 5,
        MaxConversationHistory = 20,
        MaxMessageLength = 1000,
        RequestTimeoutSeconds = 15,
        SupplierTimeoutSeconds = 15,
        RateLimitPerMinute = 20,
        MaxSearchResultsReturned = 15
    };

    public static async Task<(AppDbContext Db, ServiceProvider Provider, BusCityCacheService BusCache)> CreateTestEnvironmentAsync()
    {
        var dbName = $"ta_test_db_{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        services.AddMemoryCache();
        services.AddLogging();

        var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<AppDbContext>();

        db.BusCities.AddRange(
            new BusCity { CityId = 9, CityName = "Hyderabad", StateName = "Telangana", IsActive = true },
            new BusCity { CityId = 4, CityName = "Bengaluru", StateName = "Karnataka", IsActive = true },
            new BusCity { CityId = 26, CityName = "Chennai", StateName = "Tamil Nadu", IsActive = true }
        );
        db.BusMarkupSettings.AddRange(
            new BusMarkupSetting { SeatType = "Seater", MarkupType = "Fixed", Value = 20m, Status = "Active" },
            new BusMarkupSetting { SeatType = "Sleeper", MarkupType = "Fixed", Value = 50m, Status = "Active" }
        );
        db.FlightAirports.AddRange(
            new FlightAirport { AirportCode = "HYD", AirportName = "Rajiv Gandhi Intl", CityName = "Hyderabad", CountryCode = "IN", IsActive = true },
            new FlightAirport { AirportCode = "DEL", AirportName = "Indira Gandhi Intl", CityName = "Delhi", CountryCode = "IN", IsActive = true },
            new FlightAirport { AirportCode = "BOM", AirportName = "Chhatrapati Shivaji", CityName = "Mumbai", CountryCode = "IN", IsActive = true }
        );
        db.HotelCities.AddRange(
            new HotelCity { CityId = 130443, CityCode = "130443", CityName = "Hyderabad", FullName = "Hyderabad, Telangana, India", HotelCount = 350, IsActive = true },
            new HotelCity { CityId = 119805, CityCode = "119805", CityName = "Goa", FullName = "Goa, India", HotelCount = 500, IsActive = true }
        );
        await db.SaveChangesAsync();

        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var busCache = new BusCityCacheService(NullLogger<BusCityCacheService>.Instance, scopeFactory);
        await busCache.ReloadAsync();

        return (db, provider, busCache);
    }

    public static TravelAssistantFunctionRegistry CreateFullRegistry(
        AppDbContext db,
        BusCityCacheService busCache,
        ISrdvBusService busService,
        ISrdvFlightService flightService,
        IHotelService hotelService,
        IPlacesService placesService,
        IAirlineLookupService airlineLookup,
        IFlightPricingService pricingService,
        ITravelAssistantKnowledgeProvider knowledge,
        TravelAssistantSettings settings)
    {
        var opts = Options.Create(settings);
        var tools = new ITravelAssistantTool[]
        {
            new SearchBusesTool(busService, busCache, db, opts, NullLogger<SearchBusesTool>.Instance),
            new GetBusDetailsTool(busService, opts, NullLogger<GetBusDetailsTool>.Instance),
            new GetBusSeatLayoutReadOnlyTool(busService, db, opts, NullLogger<GetBusSeatLayoutReadOnlyTool>.Instance),
            new SearchFlightsTool(flightService, placesService, airlineLookup, pricingService, db, opts, NullLogger<SearchFlightsTool>.Instance),
            new GetFlightFareQuoteTool(flightService, pricingService, opts, NullLogger<GetFlightFareQuoteTool>.Instance),
            new GetFlightFareRulesTool(flightService, opts, NullLogger<GetFlightFareRulesTool>.Instance),
            new GetFlightSeatMapReadOnlyTool(flightService, opts, NullLogger<GetFlightSeatMapReadOnlyTool>.Instance),
            new SearchHotelsTool(hotelService, placesService, db, opts, NullLogger<SearchHotelsTool>.Instance),
            new GetHotelInfoTool(hotelService, opts, NullLogger<GetHotelInfoTool>.Instance),
            new GetHotelRoomsTool(hotelService, opts, NullLogger<GetHotelRoomsTool>.Instance),
            new RecheckHotelAvailabilityReadOnlyTool(hotelService, opts, NullLogger<RecheckHotelAvailabilityReadOnlyTool>.Instance),
            new CompareTravelOptionsTool(),
            new FilterStoredResultsTool(opts),
            new SearchTravelFaqTool(knowledge),
            new BuildTravelNavigationTool(knowledge)
        };

        return new TravelAssistantFunctionRegistry(tools);
    }
}

internal sealed class FakeGeminiTravelAssistantClient : IGeminiTravelAssistantClient
{
    private readonly Func<GeminiTurnRequest, int, CancellationToken, Task<GeminiTurnResult>> _handler;
    private int _callCount;

    public FakeGeminiTravelAssistantClient(
        Func<GeminiTurnRequest, int, CancellationToken, Task<GeminiTurnResult>> handler,
        bool isConfigured = true)
    {
        _handler = handler;
        IsConfigured = isConfigured;
    }

    public bool IsConfigured { get; }
    public int CallCount => _callCount;
    public List<GeminiTurnRequest> CapturedRequests { get; } = new();

    public Task<GeminiTurnResult> GenerateTurnAsync(GeminiTurnRequest request, CancellationToken cancellationToken = default)
    {
        CapturedRequests.Add(request);
        var idx = Interlocked.Increment(ref _callCount);
        return _handler(request, idx, cancellationToken);
    }
}

internal sealed class FakeSrdvBusService : ISrdvBusService
{
    public List<string> InvokedMethods { get; } = new();
    public Func<BusSearchProxyRequestDto, Task<string>>? OnSearchBusesProxyAsync { get; set; }
    public Func<BusBoardingPointsProxyRequestDto, Task<string>>? OnGetBoardingPointsProxyAsync { get; set; }
    public Func<BusSeatLayoutProxyRequestDto, Task<string>>? OnGetSeatLayoutProxyAsync { get; set; }

    public Task<string> AuthenticateAsync() => Task.FromResult("token");
    public Task<List<BusCityDto>> SearchBusCitiesAsync(string query) => Task.FromResult(new List<BusCityDto>());
    public string MapCityCodeToName(string cityCode) => cityCode == "9" ? "Hyderabad" : (cityCode == "4" ? "Bengaluru" : cityCode);
    public Task<List<SrdvBusOfferDto>> SearchBusesAsync(string originId, string destinationId, string journeyDate) => Task.FromResult(new List<SrdvBusOfferDto>());
    public Task<(string RawJson, List<SrdvBusOfferDto> Buses)> SearchBusesWithRawAsync(string originId, string destinationId, string journeyDate) => Task.FromResult(("{}", new List<SrdvBusOfferDto>()));
    public Task<SrdvBoardingDroppingDetailsDto> GetBoardingPointDetailsAsync(string traceId, long srdvIndex, string resultIndex) => Task.FromResult(new SrdvBoardingDroppingDetailsDto());
    public Task<List<SrdvSeatDto>> GetSeatLayoutAsync(string traceId, long srdvIndex, string resultIndex, string? boardingPointId = null, string? droppingPointId = null) => Task.FromResult(new List<SrdvSeatDto>());
    public Task<string> GetSeatLayoutRawAsync(string traceId, long srdvIndex, string resultIndex, string? boardingPointId = null, string? droppingPointId = null) => Task.FromResult("{}");

    public Task<string> SearchBusesProxyAsync(BusSearchProxyRequestDto request)
    {
        InvokedMethods.Add(nameof(SearchBusesProxyAsync));
        if (OnSearchBusesProxyAsync != null) return OnSearchBusesProxyAsync(request);
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": 0, "ErrorMessage": "" },
          "TraceId": "900101",
          "Result": [
            {
              "ResultIndex": "R1",
              "SrdvIndex": 1,
              "TravelsName": "Orange Travels",
              "BusType": "A/C Sleeper (2+1)",
              "AC": true,
              "Sleeper": true,
              "Seater": false,
              "DepartureTime": "2026-12-04T19:30:00",
              "ArrivalTime": "2026-12-05T06:00:00",
              "AvailableSeats": 18,
              "BpDpSeatLayout": false,
              "Price": [{ "BaseFare": "850", "PublishedFare": "850" }],
              "BoardingPointsDetails": [{ "CityPointName": "Kukatpally", "CityPointTime": "19:30" }],
              "DroppingPointsDetails": [{ "CityPointName": "Majestic", "CityPointTime": "06:00" }]
            },
            {
              "ResultIndex": "R2",
              "SrdvIndex": 1,
              "TravelsName": "VRL Travels",
              "BusType": "Non A/C Seater/Sleeper",
              "AC": false,
              "Sleeper": true,
              "Seater": true,
              "DepartureTime": "2026-12-04T20:00:00",
              "ArrivalTime": "2026-12-05T07:30:00",
              "AvailableSeats": 10,
              "BpDpSeatLayout": false,
              "Price": [{ "BaseFare": "650", "PublishedFare": "650" }],
              "BoardingPointsDetails": [{ "CityPointName": "Ameerpet", "CityPointTime": "20:00" }],
              "DroppingPointsDetails": [{ "CityPointName": "Madiwala", "CityPointTime": "07:30" }]
            },
            {
              "ResultIndex": "R3",
              "SrdvIndex": 1,
              "TravelsName": "Morning Star Luxury",
              "BusType": "Volvo Multi-Axle A/C Sleeper",
              "AC": true,
              "Sleeper": true,
              "Seater": false,
              "DepartureTime": "2026-12-04T21:15:00",
              "ArrivalTime": "2026-12-05T06:30:00",
              "AvailableSeats": 9,
              "BpDpSeatLayout": false,
              "Price": [{ "BaseFare": "1350", "PublishedFare": "1350" }],
              "BoardingPointsDetails": [{ "CityPointName": "Gachibowli", "CityPointTime": "21:15" }],
              "DroppingPointsDetails": [{ "CityPointName": "Electronic City", "CityPointTime": "06:30" }]
            }
          ]
        }
        """);
    }

    public Task<string> GetBoardingPointDetailsProxyAsync(BusBoardingPointsProxyRequestDto request)
    {
        InvokedMethods.Add(nameof(GetBoardingPointDetailsProxyAsync));
        if (OnGetBoardingPointsProxyAsync != null) return OnGetBoardingPointsProxyAsync(request);
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": 0 },
          "BoardingPointsDetails": [
            { "CityPointIndex": "BP1", "CityPointName": "Ameerpet", "CityPointTime": "19:15", "CityPointLandmark": "Near Metro" },
            { "CityPointIndex": "BP2", "CityPointName": "Kukatpally", "CityPointTime": "19:30", "CityPointLandmark": "KPHB Phase 1" }
          ],
          "DroppingPointsDetails": [
            { "CityPointIndex": "DP1", "CityPointName": "Majestic", "CityPointTime": "06:00" }
          ]
        }
        """);
    }

    public Task<string> GetSeatLayoutProxyAsync(BusSeatLayoutProxyRequestDto request)
    {
        InvokedMethods.Add(nameof(GetSeatLayoutProxyAsync));
        if (OnGetSeatLayoutProxyAsync != null) return OnGetSeatLayoutProxyAsync(request);
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": 0 },
          "Result": {
            "row0": [
              { "SeatName": "L1", "SeatStatus": "Available", "SeatType": "Sleeper", "IsUpper": false, "IsLadiesSeat": false, "RowNo": 0, "ColumnNo": 0, "Price": { "BaseFare": "850" } },
              { "SeatName": "L2", "SeatStatus": "Booked", "SeatType": "Sleeper", "IsUpper": false, "IsLadiesSeat": true, "RowNo": 0, "ColumnNo": 1, "Price": { "BaseFare": "850" } }
            ]
          },
          "ResultUpperSeat": {
            "row0": [
              { "SeatName": "U1", "SeatStatus": "Available", "SeatType": "Sleeper", "IsUpper": true, "IsLadiesSeat": false, "RowNo": 0, "ColumnNo": 0, "Price": { "BaseFare": "800" } }
            ]
          }
        }
        """);
    }

    public Task<string> GetBusImagesProxyAsync(BusImagesProxyRequestDto request) => Task.FromResult("{}");

    // Forbidden mutation methods - must never be invoked by TravelAssistant
    public Task<SrdvBusBookingResponseDto> BookBusAsync(SrdvBusBookingRequestDto request, string blockKey) => throw new InvalidOperationException("Forbidden booking call");
    public Task<(bool Success, string ErrorMessage, decimal CancellationCharge, decimal RefundAmount)> CancelTicketAsync(string traceId, string seatName, string remark) => throw new InvalidOperationException("Forbidden cancel call");
    public Task<SrdvBusCancelResponseDto> CancelTicketV9Async(long traceId, List<string> seatNames, string remarks) => throw new InvalidOperationException("Forbidden cancel call");
    public Task<string> BlockBusProxyAsync(SrdvBusBookingRequestDto request) => throw new InvalidOperationException("Forbidden block call");
    public Task<string> BookBusProxyAsync(long traceId, string resultIndex) => throw new InvalidOperationException("Forbidden book call");
    public Task<SrdvMasterWalletBalanceResponseDto> GetSrdvMasterWalletBalanceAsync(string? endUserIp = null) => throw new InvalidOperationException("Forbidden balance call");
    public Task<string> GetSrdvMasterWalletBalanceRawAsync(string? endUserIp = null) => throw new InvalidOperationException("Forbidden balance call");
    public Task<string> GetSrdvMasterWalletLogAsync(string endUserIp) => throw new InvalidOperationException("Forbidden balance log call");
    public Task<SrdvBusBookingDetailsResponseDto> GetBookingDetailsAsync(string traceId) => throw new InvalidOperationException("Forbidden booking details call");
}

internal sealed class FakeSrdvFlightService : ISrdvFlightService
{
    public List<string> InvokedMethods { get; } = new();
    public Func<AirSearchRequestDto, Task<string>>? OnSearchFlightsRawAsync { get; set; }
    public Func<AirFareQuoteRequestDto, Task<string>>? OnGetFareQuoteRawAsync { get; set; }

    public Task<string> AuthenticateAsync() => Task.FromResult("token");
    public Task<List<FlightOfferDto>> SearchFlightsAsync(string origin, string destination, DateTime departureDate, int adultCount = 1, int childCount = 0, int infantCount = 0) => Task.FromResult(new List<FlightOfferDto>());
    public Task<string> RecheckSearchRawAsync(AirRecheckSearchRequestDto request) => Task.FromResult("{}");
    public Task<string> GetCalendarFareRawAsync(CalendarFareRequestDto request) => Task.FromResult("{}");
    public Task<FlightFareQuoteDto> GetFareQuoteAsync(string traceId, string resultIndex) => Task.FromResult(new FlightFareQuoteDto());

    public Task<string> SearchFlightsRawAsync(AirSearchRequestDto request)
    {
        InvokedMethods.Add(nameof(SearchFlightsRawAsync));
        if (OnSearchFlightsRawAsync != null) return OnSearchFlightsRawAsync(request);
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": "0", "ErrorMessage": "" },
          "TraceId": "770011",
          "Results": [[
            {
              "ResultIndex": "OB1",
              "SrdvIndex": "1",
              "SrdvType": "MixAPI",
              "IsLCC": true,
              "IsRefundable": false,
              "Fare": { "BaseFare": 3500, "Tax": 700, "PublishedFare": 4200, "OfferedFare": 4200 },
              "Segments": [[
                {
                  "Airline": { "AirlineCode": "6E", "AirlineName": "IndiGo", "FlightNumber": "6E-512" },
                  "Origin": { "Airport": { "AirportCode": "HYD", "CityCode": "HYD" }, "DepTime": "2026-12-10T07:30:00" },
                  "Destination": { "Airport": { "AirportCode": "DEL", "CityCode": "DEL" }, "ArrTime": "2026-12-10T09:45:00" },
                  "Duration": 135,
                  "Baggage": "15 KG",
                  "CabinBaggage": "7 KG",
                  "NoOfSeatAvailable": 7
                }
              ]]
            },
            {
              "ResultIndex": "OB2",
              "SrdvIndex": "1",
              "SrdvType": "MixAPI",
              "IsLCC": false,
              "IsRefundable": true,
              "Fare": { "BaseFare": 4900, "Tax": 900, "PublishedFare": 5800, "OfferedFare": 5800 },
              "Segments": [[
                {
                  "Airline": { "AirlineCode": "AI", "AirlineName": "Air India", "FlightNumber": "AI-840" },
                  "Origin": { "Airport": { "AirportCode": "HYD", "CityCode": "HYD" }, "DepTime": "2026-12-10T10:00:00" },
                  "Destination": { "Airport": { "AirportCode": "BOM", "CityCode": "BOM" }, "ArrTime": "2026-12-10T11:20:00" },
                  "Duration": 80,
                  "Baggage": "20 KG",
                  "CabinBaggage": "7 KG",
                  "NoOfSeatAvailable": 5
                },
                {
                  "Airline": { "AirlineCode": "AI", "AirlineName": "Air India", "FlightNumber": "AI-806" },
                  "Origin": { "Airport": { "AirportCode": "BOM", "CityCode": "BOM" }, "DepTime": "2026-12-10T13:00:00" },
                  "Destination": { "Airport": { "AirportCode": "DEL", "CityCode": "DEL" }, "ArrTime": "2026-12-10T15:10:00" },
                  "Duration": 130
                }
              ]]
            }
          ]]
        }
        """);
    }

    public Task<string> GetFareRuleRawAsync(AirFareRuleRequestDto request)
    {
        InvokedMethods.Add(nameof(GetFareRuleRawAsync));
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": "0" },
          "Results": [
            { "FareBasisCode": "SAVER", "FareRuleDetail": "<p>Cancellation fee INR 3000 before 24h.</p>" }
          ]
        }
        """);
    }

    public Task<string> GetFareQuoteRawAsync(AirFareQuoteRequestDto request)
    {
        InvokedMethods.Add(nameof(GetFareQuoteRawAsync));
        if (OnGetFareQuoteRawAsync != null) return OnGetFareQuoteRawAsync(request);
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": "0" },
          "Results": {
            "IsPriceChanged": false,
            "IsRefundable": false,
            "Fare": { "BaseFare": 3500, "Tax": 700, "PublishedFare": 4200 },
            "Segments": [[
              {
                "Airline": { "AirlineCode": "6E", "AirlineName": "IndiGo" },
                "Origin": { "Airport": { "AirportCode": "HYD" } },
                "Destination": { "Airport": { "AirportCode": "DEL" } },
                "Baggage": "15 KG",
                "CabinBaggage": "7 KG"
              }
            ]]
          }
        }
        """);
    }

    public Task<string> GetFareQuoteRawAsync(AirFareRuleRequestDto request) => GetFareQuoteRawAsync(new AirFareQuoteRequestDto { TraceId = request.TraceId, ResultIndex = request.ResultIndex });

    public Task<string> GetSSRRawAsync(AirFareRuleRequestDto request)
    {
        InvokedMethods.Add(nameof(GetSSRRawAsync));
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": "0" },
          "Results": {
            "Baggage": [[{ "Code": "XBPA", "Description": "Extra 5 KG", "Price": 1500 }]],
            "MealDynamic": [[{ "Code": "VGML", "Description": "Veg Sandwich", "Price": 350 }]]
          }
        }
        """);
    }

    public Task<string> GetSeatMapRawAsync(AirFareRuleRequestDto request)
    {
        InvokedMethods.Add(nameof(GetSeatMapRawAsync));
        return Task.FromResult("""
        {
          "Error": { "ErrorCode": "0" },
          "SeatDynamic": [{
            "SegmentSeat": [{
              "RowSeats": [{
                "Seats": [
                  { "Code": "1A", "RowNo": "1", "SeatNo": "A", "AvailablityType": "1", "SeatType": "Window", "Price": 500 },
                  { "Code": "1B", "RowNo": "1", "SeatNo": "B", "AvailablityType": "3", "SeatType": "Middle", "Price": 0 }
                ]
              }]
            }]
          }]
        }
        """);
    }

    // Forbidden mutation methods
    public Task<string> TicketLCCRawAsync(TicketLCCRequestDto request) => throw new InvalidOperationException("Forbidden TicketLCC call");
    public Task<string> HoldGDSRawAsync(HoldGDSRequestDto request) => throw new InvalidOperationException("Forbidden HoldGDS call");
    public Task<string> TicketGDSRawAsync(TicketGDSRequestDto request) => throw new InvalidOperationException("Forbidden TicketGDS call");
    public Task<string> GetBookingDetailsRawAsync(AirBookingDetailsRequestDto request) => throw new InvalidOperationException("Forbidden booking details call");
    public Task<string> GetBookingDetailsRawAsync(long traceId) => throw new InvalidOperationException("Forbidden booking details call");
    public Task<FlightBookingResponseDto> BookFlightAsync(FlightBookingRequestDto request) => throw new InvalidOperationException("Forbidden booking call");
    public Task<FlightBookingResponseDto> TicketLccFlightAsync(FlightBookingRequestDto request) => throw new InvalidOperationException("Forbidden booking call");
    public Task<FlightTicketResponseDto> TicketFlightAsync(string pnr, string bookingId) => throw new InvalidOperationException("Forbidden ticketing call");
    public Task<string> SendChangeRequestRawAsync(SendChangeRequestDto request) => throw new InvalidOperationException("Forbidden cancel call");
    public Task<string> GetCancelStatusRawAsync(GetCancelStatusRequestDto request) => throw new InvalidOperationException("Forbidden cancel call");
    public Task<string> GetCancellationChargesRawAsync(GetCancellationChargesRequestDto request) => throw new InvalidOperationException("Forbidden cancel call");
    public Task<string> GetApiBalanceCheckRawAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException("Forbidden balance call");
    public Task<string> GetApiBalanceLogRawAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException("Forbidden balance call");
    public Task<BalanceResponseDto> GetApiBalanceCheckAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException("Forbidden balance call");
    public Task<BalanceLogResponseDto> GetApiBalanceLogAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException("Forbidden balance call");
}

internal sealed class FakeHotelService : IHotelService
{
    public List<string> InvokedMethods { get; } = new();
    public Func<SrdvHotelSearchRequestDto, Task<PickNBookHotelSearchResponseDto>>? OnSearchHotelsMultiLevelAsync { get; set; }

    public Task<PickNBookHotelSearchResponseDto> SearchHotelsAsync(string cityCode, DateTime checkInDate, DateTime checkOutDate, int adults = 1, int rooms = 1, int children = 0, int[]? childAges = null, string preferredHotel = "", int minRating = 1, int maxRating = 5, string bookingMode = "5", string guestNationality = "IN")
        => Task.FromResult(new PickNBookHotelSearchResponseDto());

    public Task<PickNBookHotelSearchResponseDto> SearchHotelsMultiLevelAsync(SrdvHotelSearchRequestDto request)
    {
        InvokedMethods.Add(nameof(SearchHotelsMultiLevelAsync));
        if (OnSearchHotelsMultiLevelAsync != null) return OnSearchHotelsMultiLevelAsync(request);
        return Task.FromResult(new PickNBookHotelSearchResponseDto
        {
            Error = new HotelSearchErrorDto { ErrorCode = 0 },
            TraceId = 550011L,
            ResultStatus = "COMPLETED",
            Results = new List<HotelSearchResultItemDto>
            {
                new()
                {
                    TraceId = 550011L,
                    ResultIndex = "H1",
                    HotelCode = "1001",
                    HotelName = "Trident Hyderabad",
                    StarRating = 5,
                    HotelLocation = "Hitech City",
                    HotelAddress = "Hitech City, Madhapur, Hyderabad",
                    City = "Hyderabad",
                    OfferedFare = 7200m,
                    Price = new HotelSearchPriceDto { B2CTotalPrice = 7200m, OfferedPrice = 7000m },
                    HotelPolicy = "Free cancellation up to 48 hours before check-in.",
                    Rooms = new List<HotelSearchRoomCategoryDto> { new() { Cateogry = "Deluxe Room" } },
                    Facilities = new List<HotelSearchFacilityItemDto> { new() { FacilitiesNames = new() { "WiFi", "Pool" } } }
                },
                new()
                {
                    TraceId = 550011L,
                    ResultIndex = "H2",
                    HotelCode = "1002",
                    HotelName = "Lemon Tree Hitech",
                    StarRating = 4,
                    HotelLocation = "Hitech City",
                    HotelAddress = "Survey 64, Hitech City, Hyderabad",
                    City = "Hyderabad",
                    OfferedFare = 2800m,
                    Price = new HotelSearchPriceDto { B2CTotalPrice = 2800m, OfferedPrice = 2650m },
                    HotelPolicy = "Free cancellation available.",
                    Rooms = new List<HotelSearchRoomCategoryDto> { new() { Cateogry = "Superior Room" } },
                    Facilities = new List<HotelSearchFacilityItemDto> { new() { FacilitiesNames = new() { "WiFi", "Breakfast" } } }
                }
            }
        });
    }

    public Task<PickNBookHotelSearchResponseDto> RecheckSearchAsync(long traceId)
    {
        InvokedMethods.Add(nameof(RecheckSearchAsync));
        return Task.FromResult(new PickNBookHotelSearchResponseDto
        {
            Error = new HotelSearchErrorDto { ErrorCode = 0 },
            TraceId = traceId,
            ResultStatus = "COMPLETED",
            Results = new List<HotelSearchResultItemDto> { new() { HotelCode = "1002", HotelName = "Lemon Tree Hitech" } }
        });
    }

    public Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(string traceId, string resultIndex, string hotelCode)
    {
        InvokedMethods.Add(nameof(GetHotelInfoAsync));
        return Task.FromResult(new PickNBookHotelInfoResponseDto
        {
            HotelInfoResult = new HotelInfoResultDto
            {
                Error = new HotelSearchErrorDto { ErrorCode = 0 },
                HotelDetails = new HotelDetailsExtendedDto
                {
                    HotelCode = hotelCode,
                    HotelName = "Lemon Tree Hitech",
                    StarRating = 4,
                    Address = "Survey 64, Hitech City, Hyderabad",
                    City = "Hyderabad",
                    HotelPolicy = "Check-in 2 PM, Check-out 12 PM",
                    HotelFacilities = new List<HotelInfoFacilityDto> { new() { Name = "Free WiFi" }, new() { Name = "Gym" } }
                }
            }
        });
    }

    public Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(HotelInfoRequestDto request) => GetHotelInfoAsync(request.TraceId?.ToString() ?? "", request.ResultIndex, request.HotelCode);

    public Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(long traceId, string resultIndex)
    {
        InvokedMethods.Add(nameof(GetHotelRoomAsync));
        return Task.FromResult(new PickNBookHotelRoomResponseDto
        {
            GetHotelRoomResult = new HotelRoomResultDto
            {
                Error = new HotelSearchErrorDto { ErrorCode = 0 },
                IsUnderCancellationAllowed = true,
                HotelRoomsDetails = new List<HotelRoomCategoryDetailsDto>
                {
                    new()
                    {
                        CategoryName = "Superior Room",
                        Rooms = new List<HotelRoomDetailItemDto>
                        {
                            new()
                            {
                                RoomIndex = "1",
                                RoomTypeName = "Superior Queen Room",
                                MealBasis = "Breakfast Included",
                                BedTypes = "Queen Bed",
                                AdultCount = 2,
                                B2CTotalPrice = 2800m,
                                FullRefundAllowed = true,
                                LastCancellationDate = "2026-12-09T23:59:00"
                            }
                        }
                    }
                }
            }
        });
    }

    public Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(HotelRoomRequestDto request) => GetHotelRoomAsync(request.TraceId, request.ResultIndex);
    public Task<HotelOfferDto?> GetOfferDetailsAsync(string offerId) => Task.FromResult<HotelOfferDto?>(null);
    public Task<PickNBookCityAutoSuggestResponseDto> CityAutoSuggestAsync(SrdvCityAutoSuggestRequestDto request, bool forceProbe = false, CancellationToken cancellationToken = default) => Task.FromResult(new PickNBookCityAutoSuggestResponseDto());
    public Task<PickNBookNearbyHotelResponseDto> GetNearbyHotelsAsync(SrdvNearbyHotelRequestDto request, CancellationToken cancellationToken = default) => Task.FromResult(new PickNBookNearbyHotelResponseDto());
    public Task<PickNBookHotelSearchResponseDto> SearchNearbyHotelsAsync(SrdvNearbyHotelSearchRequestDto request, CancellationToken cancellationToken = default) => Task.FromResult(new PickNBookHotelSearchResponseDto());

    // Forbidden mutation methods
    public Task<HotelBookingResponseDto> BookHotelAsync(string offerId, string guestName, string guestEmail, string guestPhone, string userId) => throw new InvalidOperationException("Forbidden BookHotel");
    public Task<bool> CancelBookingAsync(HotelReservation reservation, string endUserIp) => throw new InvalidOperationException("Forbidden CancelBooking");
    public Task<PickNBookBalanceResponseDto> GetApiBalanceAsync(string endUserIp) => throw new InvalidOperationException("Forbidden Balance");
    public Task<PickNBookBalanceLogResponseDto> GetApiBalanceLogAsync(string endUserIp) => throw new InvalidOperationException("Forbidden BalanceLog");
    public Task<PickNBookBlockRoomResponseDto> BlockRoomAsync(BlockRoomRequestDto request) => throw new InvalidOperationException("Forbidden BlockRoom");
    public Task<PickNBookBookRoomResponseDto> BookRoomAsync(HotelBookRequestDto request) => throw new InvalidOperationException("Forbidden BookRoom");
    public Task<SendChangeResponseDto> CancelRoomAsync(HotelCancelRequestDto request) => throw new InvalidOperationException("Forbidden CancelRoom");
    public Task<BalanceResponseDto> GetBalanceAsync(BalanceRequestDto? request = null) => throw new InvalidOperationException("Forbidden Balance");
    public Task<BalanceLogResponseDto> GetBalanceLogAsync(BalanceLogRequestDto? request = null) => throw new InvalidOperationException("Forbidden BalanceLog");
    public Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(long traceId) => throw new InvalidOperationException("Forbidden BookingDetails");
    public Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(HotelBookingDetailsRequestDto request) => throw new InvalidOperationException("Forbidden BookingDetails");
    public Task<HotelCancelResponseDto> CancelBookingAsync(long traceId, string remarks) => throw new InvalidOperationException("Forbidden CancelBooking");
    public Task<HotelCancelResponseDto> CancelBookingAsync(HotelCancelBookingRequestDto request) => throw new InvalidOperationException("Forbidden CancelBooking");
}

internal sealed class FakePlacesService : IPlacesService
{
    public Task<List<PlaceSuggestionDto>> GetPlacesAsync(string? query, string tripType = "all", string field = "all", string? requestType = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        var q = (query ?? "").Trim().ToLowerInvariant();
        if (tripType == "flight")
        {
            if (q.Contains("hyd")) return Task.FromResult(new List<PlaceSuggestionDto> { new() { CityName = "Hyderabad", AirportCode = "HYD", TripType = "flight" } });
            if (q.Contains("del")) return Task.FromResult(new List<PlaceSuggestionDto> { new() { CityName = "Delhi", AirportCode = "DEL", TripType = "flight" } });
        }
        if (tripType == "hotel")
        {
            if (q.Contains("hyd")) return Task.FromResult(new List<PlaceSuggestionDto> { new() { CityName = "Hyderabad", CityId = "130443", SearchCityId = "130443", TripType = "hotel" } });
            if (q.Contains("goa")) return Task.FromResult(new List<PlaceSuggestionDto> { new() { CityName = "Goa", CityId = "119805", SearchCityId = "119805", TripType = "hotel" } });
        }
        return Task.FromResult(new List<PlaceSuggestionDto>());
    }
}

internal sealed class FakeAirlineLookupService : IAirlineLookupService
{
    public string GetAirlineName(string airlineCode, string? fallback = null) => airlineCode switch
    {
        "6E" => "IndiGo",
        "AI" => "Air India",
        _ => fallback ?? airlineCode
    };

    public Task<string> GetAirlineNameAsync(string airlineCode, string? fallback = null, CancellationToken cancellationToken = default)
        => Task.FromResult(GetAirlineName(airlineCode, fallback));

    public Task<IReadOnlyList<FlightAirlineDto>> GetAllAirlinesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FlightAirlineDto>>(Array.Empty<FlightAirlineDto>());

    public void InvalidateCache() { }
}

internal sealed class FakeFlightPricingService : IFlightPricingService
{
    public Task<FlightPricingBreakdownDto> CalculatePricingAsync(decimal supplierBaseFare, decimal supplierTaxAmount, string airlineCode, string airlineName, string origin, string destination, DateTime departureDate, string travelClass, TripType tripType, int passengerCount, string? couponCode, string userId, int? selectedPromotionId = null)
    {
        var total = supplierBaseFare + supplierTaxAmount;
        return Task.FromResult(new FlightPricingBreakdownDto
        {
            SupplierBaseFare = supplierBaseFare,
            SupplierTaxAmount = supplierTaxAmount,
            SupplierTotalFare = total,
            FinalAmount = total
        });
    }
}

internal sealed class UnconfiguredSpeechProvider : ITravelAssistantSpeechProvider
{
    public bool IsConfigured => false;
    public Task<SpeechTranscriptionResult> TranscribeAsync(byte[] audioBytes, string mimeType, string? languageHint = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new SpeechTranscriptionResult { Success = false, ErrorCode = "SPEECH_PROVIDER_NOT_CONFIGURED", ErrorMessage = "Not configured." });
    public Task<SpeechSynthesisResult> SynthesizeAsync(string text, string? languageCode = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new SpeechSynthesisResult { Success = false, ErrorCode = "SPEECH_TTS_UNAVAILABLE" });
}

internal sealed class FakeBookingHistoryService : IBookingHistoryService
{
    public List<BookingHistoryDto> Items { get; set; } = new();

    public Task<List<BookingHistoryDto>> GetBookingHistoryAsync(string userId, string? type = null)
    {
        var list = Items.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(type) && !type.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            list = list.Where(b => string.Equals(b.TripType, type, StringComparison.OrdinalIgnoreCase));
        }
        return Task.FromResult(list.ToList());
    }
}

internal sealed class FakeTravelAssistantPlacesService : ITravelAssistantPlacesService
{
    public Task<TravelAssistantNearbyPlacesResult> DiscoverNearbyPlacesAsync(
        string? destination,
        double? latitude,
        double? longitude,
        string? category,
        int radiusKm,
        CancellationToken cancellationToken = default)
    {
        var center = string.IsNullOrWhiteSpace(destination) ? "Mysore" : destination.Trim();
        return Task.FromResult(new TravelAssistantNearbyPlacesResult
        {
            Success = true,
            Provider = "FakePlaces",
            CenterName = center,
            CenterLatitude = latitude ?? 12.2958,
            CenterLongitude = longitude ?? 76.6394,
            RadiusKm = radiusKm,
            Category = category ?? "all",
            Places = new List<TravelAssistantPlaceItem>
            {
                new()
                {
                    Name = $"{center} Palace",
                    Category = "Historic",
                    DistanceKm = 1.4,
                    DistanceLabel = "1.4 km",
                    Description = "Famous heritage landmark",
                    Latitude = 12.3052,
                    Longitude = 76.6552,
                    NavigationUrl = "https://www.google.com/maps/dir/?api=1&destination=12.3052,76.6552"
                }
            }
        });
    }
}
