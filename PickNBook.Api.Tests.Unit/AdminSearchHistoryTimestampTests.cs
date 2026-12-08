using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PickNBook.Api.Controllers;
using PickNBook.Api.Controllers.Admin;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace PickNBook.Api.Tests.Unit;

public class AdminSearchHistoryTimestampTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ITestOutputHelper _output;

    public AdminSearchHistoryTimestampTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task SearchHistoryEndpoints_MorningUtcRecord_ExposesTimestampMismatchAcrossBusFlightAndHotel()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"SearchHistoryTimestampTest_{Guid.NewGuid()}")
            .Options;

        await using var dbContext = new AppDbContext(options);

        // Today 8th Dec 09:51 AM IST == 04:21 AM UTC.
        // MySQL/Pomelo returns DateTime with DateTimeKind.Unspecified.
        var morningUtcFromDb = new DateTime(2026, 12, 8, 4, 21, 0, DateTimeKind.Unspecified);

        dbContext.BusSearchLogs.Add(new BusSearchLog
        {
            Id = 1,
            FromCity = "Hyderabad",
            ToCity = "Bangalore",
            JourneyDate = new DateOnly(2026, 12, 10),
            SearchedAtUtc = morningUtcFromDb
        });

        dbContext.FlightSearchLogs.Add(new FlightSearchLog
        {
            Id = 1,
            FromCity = "HYD",
            FromCityName = "Hyderabad",
            ToCity = "BLR",
            ToCityName = "Bengaluru",
            TripType = "1",
            Adults = 1,
            SearchedAtUtc = morningUtcFromDb
        });

        dbContext.HotelSearchLogs.Add(new HotelSearchLog
        {
            Id = 1,
            SearchQuery = "Hyderabad",
            CityName = "Hyderabad",
            CityId = null,
            CheckInDate = new DateOnly(2026, 12, 10),
            CheckOutDate = new DateOnly(2026, 12, 11),
            Adults = 2,
            Rooms = 1,
            SearchedAtUtc = morningUtcFromDb
        });

        await dbContext.SaveChangesAsync();

        var busController = new AdminBusController(
            dbContext,
            new StubSrdvBusService(),
            cache: null!,
            notificationService: null!,
            ticketEmailService: null!,
            ticketPdfService: null!);

        var flightController = new AdminFlightSearchLogsController(dbContext);

        var hotelController = new AdminHotelController(
            dbContext,
            hotelService: null!,
            NullLogger<AdminHotelController>.Instance,
            notificationService: null!,
            ticketPdfService: null!,
            ticketEmailService: null!,
            refundCalculator: null!);

        var busResult = Assert.IsType<OkObjectResult>(await busController.GetSearchHistory(500));
        var flightResult = Assert.IsType<OkObjectResult>(await flightController.GetFlightSearchLogs(500));
        var hotelResult = Assert.IsType<OkObjectResult>(await hotelController.GetSearchHistory(null));

        var busJson = JsonSerializer.Serialize(busResult.Value, WebJsonOptions);
        var flightJson = JsonSerializer.Serialize(flightResult.Value, WebJsonOptions);
        var hotelJson = JsonSerializer.Serialize(hotelResult.Value, WebJsonOptions);

        _output.WriteLine($"BUS JSON:    {busJson}");
        _output.WriteLine($"FLIGHT JSON: {flightJson}");
        _output.WriteLine($"HOTEL JSON:  {hotelJson}");

        using var busDoc = JsonDocument.Parse(busJson);
        using var flightDoc = JsonDocument.Parse(flightJson);
        using var hotelDoc = JsonDocument.Parse(hotelJson);

        var busSearchedAtUtcRaw = busDoc.RootElement[0].GetProperty("searchedAtUtc").GetString()!;
        var busSearchedAtIstRaw = busDoc.RootElement[0].GetProperty("searchedAtIst").GetString()!;
        var flightSearchedAtUtcRaw = flightDoc.RootElement[0].GetProperty("searchedAtUtc").GetString()!;
        var flightSearchedAtIstRaw = flightDoc.RootElement[0].GetProperty("searchedAtIst").GetString()!;
        var hotelSearchedAtUtcRaw = hotelDoc.RootElement[0].GetProperty("searchedAtUtc").GetString()!;
        var hotelSearchedAtIstRaw = hotelDoc.RootElement[0].GetProperty("searchedAtIst").GetString()!;

        // All three endpoints now emit genuine UTC ("...Z") for searchedAtUtc and explicit +05:30 offset for searchedAtIst.
        Assert.Equal("2026-12-08T04:21:00Z", busSearchedAtUtcRaw);
        Assert.Equal("2026-12-08T09:51:00+05:30", busSearchedAtIstRaw);
        Assert.Equal("2026-12-08T04:21:00Z", flightSearchedAtUtcRaw);
        Assert.Equal("2026-12-08T09:51:00+05:30", flightSearchedAtIstRaw);
        Assert.Equal("2026-12-08T04:21:00Z", hotelSearchedAtUtcRaw);
        Assert.Equal("2026-12-08T09:51:00+05:30", hotelSearchedAtIstRaw);

        // Simulate what a browser in IST (+05:30) renders when parsing either field with new Date(isoString):
        var istOffset = TimeSpan.FromHours(5.5);
        foreach (var raw in new[]
        {
            busSearchedAtUtcRaw,
            busSearchedAtIstRaw,
            flightSearchedAtUtcRaw,
            flightSearchedAtIstRaw,
            hotelSearchedAtUtcRaw,
            hotelSearchedAtIstRaw
        })
        {
            var rendered = DateTimeOffset.Parse(raw).ToOffset(istOffset);
            Assert.Equal(2026, rendered.Year);
            Assert.Equal(12, rendered.Month);
            Assert.Equal(8, rendered.Day);
            Assert.Equal(9, rendered.Hour);
            Assert.Equal(51, rendered.Minute);
        }
    }

    private sealed class StubSrdvBusService : ISrdvBusService
    {
        public string MapCityCodeToName(string cityCode) => cityCode;
        public Task<string> AuthenticateAsync() => throw new NotImplementedException();
        public Task<List<BusCityDto>> SearchBusCitiesAsync(string query) => throw new NotImplementedException();
        public Task<List<SrdvBusOfferDto>> SearchBusesAsync(string originId, string destinationId, string journeyDate) => throw new NotImplementedException();
        public Task<(string RawJson, List<SrdvBusOfferDto> Buses)> SearchBusesWithRawAsync(string originId, string destinationId, string journeyDate) => throw new NotImplementedException();
        public Task<SrdvBusBookingResponseDto> BookBusAsync(SrdvBusBookingRequestDto request, string blockKey) => throw new NotImplementedException();
        public Task<SrdvBoardingDroppingDetailsDto> GetBoardingPointDetailsAsync(string traceId, long srdvIndex, string resultIndex) => throw new NotImplementedException();
        public Task<List<SrdvSeatDto>> GetSeatLayoutAsync(string traceId, long srdvIndex, string resultIndex, string? boardingPointId = null, string? droppingPointId = null) => throw new NotImplementedException();
        public Task<string> GetSeatLayoutRawAsync(string traceId, long srdvIndex, string resultIndex, string? boardingPointId = null, string? droppingPointId = null) => throw new NotImplementedException();
        public Task<(bool Success, string ErrorMessage, decimal CancellationCharge, decimal RefundAmount)> CancelTicketAsync(string traceId, string seatName, string remark) => throw new NotImplementedException();
        public Task<SrdvBusCancelResponseDto> CancelTicketV9Async(long traceId, List<string> seatNames, string remarks) => throw new NotImplementedException();
        public Task<string> SearchBusesProxyAsync(BusSearchProxyRequestDto request) => throw new NotImplementedException();
        public Task<string> GetSeatLayoutProxyAsync(BusSeatLayoutProxyRequestDto request) => throw new NotImplementedException();
        public Task<string> GetBoardingPointDetailsProxyAsync(BusBoardingPointsProxyRequestDto request) => throw new NotImplementedException();
        public Task<string> GetBusImagesProxyAsync(BusImagesProxyRequestDto request) => throw new NotImplementedException();
        public Task<string> BlockBusProxyAsync(SrdvBusBookingRequestDto request) => throw new NotImplementedException();
        public Task<string> BookBusProxyAsync(long traceId, string resultIndex) => throw new NotImplementedException();
        public Task<SrdvMasterWalletBalanceResponseDto> GetSrdvMasterWalletBalanceAsync(string? endUserIp = null) => throw new NotImplementedException();
        public Task<string> GetSrdvMasterWalletBalanceRawAsync(string? endUserIp = null) => throw new NotImplementedException();
        public Task<string> GetSrdvMasterWalletLogAsync(string endUserIp) => throw new NotImplementedException();
        public Task<SrdvBusBookingDetailsResponseDto> GetBookingDetailsAsync(string traceId) => throw new NotImplementedException();
    }
}
