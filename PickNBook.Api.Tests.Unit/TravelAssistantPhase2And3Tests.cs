using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;
using Xunit;

namespace PickNBook.Api.Tests.Unit;

public class TravelAssistantPhase2And3Tests
{
    [Fact]
    public async Task SearchBusesTool_ReturnsFilteredAcSleeperUnder1000_WithMarkupAndSessionRefs()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var busService = new FakeSrdvBusService();
        var tool = new SearchBusesTool(busService, busCache, db, Options.Create(settings), NullLogger<SearchBusesTool>.Instance);
        var session = new TravelAssistantSessionDto { SessionId = "s1", ConversationId = "c1" };

        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(1)).ToString("yyyy-MM-dd");
        using var args = JsonDocument.Parse($$"""
        {
          "origin": "Hyderabad",
          "destination": "Bangalore",
          "travelDate": "{{tomorrow}}",
          "busType": "AC",
          "seatType": "sleeper",
          "maxPrice": 1000
        }
        """);

        var res = await tool.ExecuteAsync(args.RootElement, session);

        Assert.True(res.Success);
        Assert.Equal("bus", res.Vertical);
        Assert.Equal("busSearchResults", res.ResultType);
        var cards = Assert.IsType<List<BusSearchCardDto>>(res.Data);

        // Orange Travels (base 850 + Sleeper markup 50 = 900) passes <= 1000 AC Sleeper;
        // VRL is Non-AC; Morning Star is 1350 + 50 = 1400 > 1000
        var orange = Assert.Single(cards);
        Assert.Equal("Orange Travels", orange.OperatorName);
        Assert.Equal(900m, orange.Fare);
        Assert.Equal("bus_1", orange.ResultRef);
        Assert.Equal("bus", session.ActiveVertical);
        Assert.Equal(tomorrow, session.TravelDate);
        Assert.True(session.TravelContext.ResultReferences.ContainsKey("bus_1"));
    }

    [Fact]
    public async Task SearchBusesTool_HandlesMissingFieldsInvalidDatesEmptyResultsAndTimeout()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var busService = new FakeSrdvBusService();
        var tool = new SearchBusesTool(busService, busCache, db, Options.Create(settings), NullLogger<SearchBusesTool>.Instance);
        var session = new TravelAssistantSessionDto();

        // Past date rejected
        using var pastArgs = JsonDocument.Parse("""{"origin":"Hyderabad","destination":"Bengaluru","travelDate":"2020-01-01"}""");
        var pastRes = await tool.ExecuteAsync(pastArgs.RootElement, session);
        Assert.False(pastRes.Success);
        Assert.Equal("INVALID_DATE", pastRes.ErrorCode);

        // Empty supplier results handled gracefully
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(1)).ToString("yyyy-MM-dd");
        busService.OnSearchBusesProxyAsync = _ => Task.FromResult("""{"Error":{"ErrorCode":0},"TraceId":"1","Result":[]}""");
        using var emptyArgs = JsonDocument.Parse($$"""{"origin":"Hyderabad","destination":"Bengaluru","travelDate":"{{tomorrow}}"}""");
        var emptyRes = await tool.ExecuteAsync(emptyArgs.RootElement, session);
        Assert.True(emptyRes.Success);
        Assert.Empty(Assert.IsType<List<BusSearchCardDto>>(emptyRes.Data));

        // Supplier exception / failure mapped cleanly
        busService.OnSearchBusesProxyAsync = _ => throw new OperationCanceledException("Timeout");
        var timeoutRes = await tool.ExecuteAsync(emptyArgs.RootElement, session);
        Assert.False(timeoutRes.Success);
        Assert.Equal("SUPPLIER_TIMEOUT", timeoutRes.ErrorCode);
    }

    [Fact]
    public async Task SearchFlightsTool_ReturnsCardsSupportsNonStopFilterAndHandlesErrors()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var flightService = new FakeSrdvFlightService();
        var tool = new SearchFlightsTool(
            flightService,
            new FakePlacesService(),
            new FakeAirlineLookupService(),
            new FakeFlightPricingService(),
            db,
            Options.Create(settings),
            NullLogger<SearchFlightsTool>.Instance);

        var session = new TravelAssistantSessionDto();
        var nextWeek = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(7)).ToString("yyyy-MM-dd");

        using var args = JsonDocument.Parse($$"""
        {
          "origin": "Hyderabad",
          "destination": "Delhi",
          "departureDate": "{{nextWeek}}",
          "nonStopOnly": true
        }
        """);

        var res = await tool.ExecuteAsync(args.RootElement, session);
        Assert.True(res.Success);
        Assert.Equal("flightSearchResults", res.ResultType);
        var cards = Assert.IsType<List<FlightSearchCardDto>>(res.Data);
        var indigo = Assert.Single(cards);
        Assert.Equal("IndiGo", indigo.Airline);
        Assert.Equal(0, indigo.Stops);
        Assert.Equal(4200m, indigo.Fare);
        Assert.Contains("SearchFlightsRawAsync", flightService.InvokedMethods);
    }

    [Fact]
    public async Task SearchHotelsTool_FiltersRatingBudgetLocationAndVerifiesFreeCancellation()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var hotelService = new FakeHotelService();
        var tool = new SearchHotelsTool(hotelService, new FakePlacesService(), db, Options.Create(settings), NullLogger<SearchHotelsTool>.Instance);
        var session = new TravelAssistantSessionDto();

        var checkIn = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(2)).ToString("yyyy-MM-dd");
        var checkOut = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(4)).ToString("yyyy-MM-dd");

        using var args = JsonDocument.Parse($$"""
        {
          "city": "Hyderabad",
          "checkIn": "{{checkIn}}",
          "checkOut": "{{checkOut}}",
          "adults": 2,
          "rooms": 1,
          "minRating": 4,
          "maxPrice": 3500,
          "freeCancellationOnly": true,
          "locationArea": "Hitech City"
        }
        """);

        var res = await tool.ExecuteAsync(args.RootElement, session);
        Assert.True(res.Success);
        Assert.Equal("hotelSearchResults", res.ResultType);
        var hotels = Assert.IsType<List<HotelSearchCardDto>>(res.Data);
        var lemonTree = Assert.Single(hotels);
        Assert.Equal("Lemon Tree Hitech", lemonTree.HotelName);
        Assert.True(lemonTree.FreeCancellation);
        Assert.Contains("SearchHotelsMultiLevelAsync", hotelService.InvokedMethods);
        Assert.Contains("GetHotelRoomAsync", hotelService.InvokedMethods);
    }

    [Fact]
    public async Task BusDetailAndSeatLayoutTools_ReturnBoardingPointsAndReadOnlyDecks()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var busService = new FakeSrdvBusService();
        var searchTool = new SearchBusesTool(busService, busCache, db, Options.Create(settings), NullLogger<SearchBusesTool>.Instance);
        var detailsTool = new GetBusDetailsTool(busService, Options.Create(settings), NullLogger<GetBusDetailsTool>.Instance);
        var layoutTool = new GetBusSeatLayoutReadOnlyTool(busService, db, Options.Create(settings), NullLogger<GetBusSeatLayoutReadOnlyTool>.Instance);

        var session = new TravelAssistantSessionDto();
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(1)).ToString("yyyy-MM-dd");
        using var searchArgs = JsonDocument.Parse($$"""{"origin":"Hyderabad","destination":"Bengaluru","travelDate":"{{tomorrow}}"}""");
        await searchTool.ExecuteAsync(searchArgs.RootElement, session);

        using var detailArgs = JsonDocument.Parse("""{"resultRef":"bus_1","pointKeyword":"Kukatpally"}""");
        var detailRes = await detailsTool.ExecuteAsync(detailArgs.RootElement, session);
        Assert.True(detailRes.Success);
        var detailCard = Assert.IsType<BusDetailsCardDto>(detailRes.Data);
        Assert.Contains(detailCard.BoardingPoints, p => p.Name.Contains("Kukatpally", StringComparison.OrdinalIgnoreCase));

        using var layoutArgs = JsonDocument.Parse("""{"resultRef":"bus_1"}""");
        var layoutRes = await layoutTool.ExecuteAsync(layoutArgs.RootElement, session);
        Assert.True(layoutRes.Success);
        var layout = Assert.IsType<BusSeatLayoutCardDto>(layoutRes.Data);
        Assert.True(layout.ReadOnly);
        Assert.Equal(3, layout.TotalSeats);
        Assert.Equal(2, layout.AvailableSeats);
        Assert.Equal(1, layout.LowerDeckAvailable);
        Assert.Equal(1, layout.UpperDeckAvailable);

        // Invalid ref handling
        using var badRef = JsonDocument.Parse("""{"resultRef":"bus_99"}""");
        var invalidRes = await layoutTool.ExecuteAsync(badRef.RootElement, session);
        Assert.False(invalidRes.Success);
        Assert.Equal("INVALID_RESULT_REF", invalidRes.ErrorCode);
    }

    [Fact]
    public async Task FlightDetailTools_FareQuoteWithSsrFareRulesAndSeatMapReadOnly_Succeed()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var flightService = new FakeSrdvFlightService();
        var pricing = new FakeFlightPricingService();
        var searchTool = new SearchFlightsTool(flightService, new FakePlacesService(), new FakeAirlineLookupService(), pricing, db, Options.Create(settings), NullLogger<SearchFlightsTool>.Instance);
        var quoteTool = new GetFlightFareQuoteTool(flightService, pricing, Options.Create(settings), NullLogger<GetFlightFareQuoteTool>.Instance);
        var rulesTool = new GetFlightFareRulesTool(flightService, Options.Create(settings), NullLogger<GetFlightFareRulesTool>.Instance);
        var seatTool = new GetFlightSeatMapReadOnlyTool(flightService, Options.Create(settings), NullLogger<GetFlightSeatMapReadOnlyTool>.Instance);

        var session = new TravelAssistantSessionDto();
        var dep = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(5)).ToString("yyyy-MM-dd");
        using var searchArgs = JsonDocument.Parse($$"""{"origin":"HYD","destination":"DEL","departureDate":"{{dep}}"}""");
        await searchTool.ExecuteAsync(searchArgs.RootElement, session);

        using var refArgs = JsonDocument.Parse("""{"resultRef":"flt_1","includeSsr":true}""");
        var quoteRes = await quoteTool.ExecuteAsync(refArgs.RootElement, session);
        Assert.True(quoteRes.Success);
        var quoteCard = Assert.IsType<FlightFareQuoteCardDto>(quoteRes.Data);
        Assert.Equal(4200m, quoteCard.FinalFare);
        Assert.Contains(quoteCard.SsrOptions, s => s.Code == "XBPA" && s.Type == "Baggage");
        Assert.Contains(quoteCard.SsrOptions, s => s.Code == "VGML" && s.Type == "Meal");

        var rulesRes = await rulesTool.ExecuteAsync(refArgs.RootElement, session);
        Assert.True(rulesRes.Success);
        var rulesCard = Assert.IsType<FlightFareRulesCardDto>(rulesRes.Data);
        Assert.Contains(rulesCard.Rules, r => r.Contains("Cancellation fee INR 3000", StringComparison.OrdinalIgnoreCase));

        var seatRes = await seatTool.ExecuteAsync(refArgs.RootElement, session);
        Assert.True(seatRes.Success);
        var seatMap = Assert.IsType<FlightSeatMapCardDto>(seatRes.Data);
        Assert.True(seatMap.ReadOnly);
        Assert.Equal(2, seatMap.TotalSeats);
        Assert.Equal(1, seatMap.AvailableSeats);
    }

    [Fact]
    public async Task HotelDetailAndRecheckTools_ReturnInfoRoomsAndAvailabilityReadOnly()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var hotelService = new FakeHotelService();
        var searchTool = new SearchHotelsTool(hotelService, new FakePlacesService(), db, Options.Create(settings), NullLogger<SearchHotelsTool>.Instance);
        var infoTool = new GetHotelInfoTool(hotelService, Options.Create(settings), NullLogger<GetHotelInfoTool>.Instance);
        var roomsTool = new GetHotelRoomsTool(hotelService, Options.Create(settings), NullLogger<GetHotelRoomsTool>.Instance);
        var recheckTool = new RecheckHotelAvailabilityReadOnlyTool(hotelService, Options.Create(settings), NullLogger<RecheckHotelAvailabilityReadOnlyTool>.Instance);

        var session = new TravelAssistantSessionDto();
        var checkIn = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(2)).ToString("yyyy-MM-dd");
        var checkOut = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(4)).ToString("yyyy-MM-dd");
        using var searchArgs = JsonDocument.Parse($$"""{"city":"Hyderabad","checkIn":"{{checkIn}}","checkOut":"{{checkOut}}"}""");
        await searchTool.ExecuteAsync(searchArgs.RootElement, session);

        using var refArgs = JsonDocument.Parse("""{"resultRef":"htl_2"}""");
        var infoRes = await infoTool.ExecuteAsync(refArgs.RootElement, session);
        Assert.True(infoRes.Success);
        var info = Assert.IsType<HotelDetailsCardDto>(infoRes.Data);
        Assert.Contains("Free WiFi", info.Facilities);

        var roomsRes = await roomsTool.ExecuteAsync(refArgs.RootElement, session);
        Assert.True(roomsRes.Success);
        var rooms = Assert.IsType<HotelRoomsCardDto>(roomsRes.Data);
        Assert.True(rooms.ReadOnly);
        Assert.True(rooms.IsUnderCancellationAllowed);
        Assert.Single(rooms.Rooms);

        using var emptyArgs = JsonDocument.Parse("{}");
        var recheckRes = await recheckTool.ExecuteAsync(emptyArgs.RootElement, session);
        Assert.True(recheckRes.Success);
        Assert.Contains("RecheckSearchAsync", hotelService.InvokedMethods);
    }

    [Fact]
    public async Task CompareAndFilterTools_ComputeDeterministicComparisonAndPreserveContext()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var busService = new FakeSrdvBusService();
        var searchTool = new SearchBusesTool(busService, busCache, db, Options.Create(settings), NullLogger<SearchBusesTool>.Instance);
        var filterTool = new FilterStoredResultsTool(Options.Create(settings));
        var compareTool = new CompareTravelOptionsTool();

        var session = new TravelAssistantSessionDto();
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5).AddDays(1)).ToString("yyyy-MM-dd");
        using var searchArgs = JsonDocument.Parse($$"""{"origin":"Hyderabad","destination":"Bengaluru","travelDate":"{{tomorrow}}"}""");
        await searchTool.ExecuteAsync(searchArgs.RootElement, session);

        // Compare bus_1 vs bus_3 by price -> bus_1 (INR 900) wins over bus_3 (INR 1400)
        using var cmpArgs = JsonDocument.Parse("""{"vertical":"bus","resultRefs":["bus_1","bus_3"],"metric":"price"}""");
        var cmpRes = await compareTool.ExecuteAsync(cmpArgs.RootElement, session);
        Assert.True(cmpRes.Success);
        var cmpDto = Assert.IsType<TravelComparisonDto>(cmpRes.Data);
        Assert.Equal("bus_1", cmpDto.RecommendedResultRef);
        Assert.Equal(2, cmpDto.Items.Count);

        // Follow-up refinement preserves route/date in session
        using var filterArgs = JsonDocument.Parse("""{"vertical":"bus","isAc":true,"isSleeper":true,"arriveBeforeTime":"07:00"}""");
        var filterRes = await filterTool.ExecuteAsync(filterArgs.RootElement, session);
        Assert.True(filterRes.Success);
        var filtered = Assert.IsType<List<BusSearchCardDto>>(filterRes.Data);
        Assert.Equal(2, filtered.Count);
        Assert.Equal("Hyderabad", session.Origin);
        Assert.Equal("Bengaluru", session.Destination);
        Assert.Equal(tomorrow, session.TravelDate);
    }
}
