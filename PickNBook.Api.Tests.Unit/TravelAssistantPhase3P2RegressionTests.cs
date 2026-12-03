using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Extensions;
using PickNBook.Api.Middleware;
using PickNBook.Api.Models;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Models.Entities;
using PickNBook.Api.Models.Entities.TravelAssistant;
using PickNBook.Api.Services;
using PickNBook.Api.Services.Implementations.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Bus;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Flight;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Hotel;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Xunit;

namespace PickNBook.Api.Tests.Unit;

public class TravelAssistantPhase3P2RegressionTests
{
    [Fact]
    public async Task RetentionHostedService_DeletesExpiredSessionsAndAgedAnalytics_PreservesActiveAndUnrelated()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var scopeProvider = provider;

        var now = DateTime.UtcNow;

        var activeSession = new TravelAssistantSession
        {
            Id = "sess_active",
            OwnerKey = "user:1",
            ActiveVertical = "bus",
            CreatedAtUtc = now.AddMinutes(-10),
            UpdatedAtUtc = now.AddMinutes(-5),
            ExpiresAtUtc = now.AddMinutes(50)
        };
        var activeConv = new TravelAssistantConversation
        {
            Id = "conv_active",
            SessionId = activeSession.Id,
            OwnerKey = "user:1",
            CreatedAtUtc = now.AddMinutes(-10),
            UpdatedAtUtc = now.AddMinutes(-5),
            ExpiresAtUtc = now.AddMinutes(50)
        };

        var expiredSession = new TravelAssistantSession
        {
            Id = "sess_expired",
            OwnerKey = "user:2",
            ActiveVertical = "flight",
            CreatedAtUtc = now.AddHours(-48),
            UpdatedAtUtc = now.AddHours(-40),
            ExpiresAtUtc = now.AddHours(-36) // Well past 24h ExpiredSessionRetentionHours
        };
        var expiredConv = new TravelAssistantConversation
        {
            Id = "conv_expired",
            SessionId = expiredSession.Id,
            OwnerKey = "user:2",
            CreatedAtUtc = now.AddHours(-48),
            UpdatedAtUtc = now.AddHours(-40),
            ExpiresAtUtc = now.AddHours(-36)
        };
        var expiredMsg = new TravelAssistantMessage
        {
            ConversationId = expiredConv.Id,
            Role = "user",
            Content = "old query",
            CreatedAtUtc = now.AddHours(-40)
        };

        var activeAnalytics = new TravelAssistantAnalyticsEvent
        {
            EventType = "search",
            Vertical = "bus",
            ConversationId = "conv_active",
            CreatedAtUtc = now.AddDays(-5),
            Success = true
        };
        var oldAnalytics = new TravelAssistantAnalyticsEvent
        {
            EventType = "search",
            Vertical = "flight",
            ConversationId = "conv_expired",
            CreatedAtUtc = now.AddDays(-120),
            Success = true
        };

        db.TravelAssistantSessions.AddRange(activeSession, expiredSession);
        db.TravelAssistantConversations.AddRange(activeConv, expiredConv);
        db.TravelAssistantMessages.Add(expiredMsg);
        db.TravelAssistantAnalyticsEvents.AddRange(activeAnalytics, oldAnalytics);
        await db.SaveChangesAsync();

        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        settings.ExpiredSessionRetentionHours = 24;
        settings.AnalyticsRetentionDays = 90;

        var cleanup = new TravelAssistantRetentionHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(settings),
            NullLogger<TravelAssistantRetentionHostedService>.Instance);

        var (delConv, delSess, delAnalytics) = await cleanup.RunCleanupOnceAsync();

        Assert.True(delConv >= 1);
        Assert.Equal(1, delSess);
        Assert.Equal(1, delAnalytics);

        db.ChangeTracker.Clear();
        Assert.NotNull(await db.TravelAssistantSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == "sess_active"));
        Assert.NotNull(await db.TravelAssistantConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == "conv_active"));
        Assert.Null(await db.TravelAssistantSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == "sess_expired"));
        Assert.Null(await db.TravelAssistantConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == "conv_expired"));
        Assert.Empty(await db.TravelAssistantMessages.AsNoTracking().Where(m => m.ConversationId == "conv_expired").ToListAsync());
        Assert.Single(await db.TravelAssistantAnalyticsEvents.AsNoTracking().ToListAsync());
        Assert.True(await db.BusCities.AsNoTracking().AnyAsync()); // Unrelated tables untouched
    }

    [Fact]
    public async Task HealthCheckFilterMiddleware_NeverFakesRedisConnected_WhenOnlyMemoryFallbackConfigured()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase($"health_{Guid.NewGuid():N}"));
        services.AddDistributedMemoryCache();
        await using var sp = services.BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = sp
        };
        ctx.Request.Path = "/api/health";
        ctx.Response.Body = new MemoryStream();

        var middleware = new HealthCheckFilterMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(ctx);

        ctx.Response.Body.Position = 0;
        var json = await new StreamReader(ctx.Response.Body, Encoding.UTF8).ReadToEndAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal("CONNECTED", doc.RootElement.GetProperty("database").GetString());
        Assert.Equal("NOT_CONFIGURED", doc.RootElement.GetProperty("redis").GetString());
        Assert.Equal("MEMORY_CACHE_FALLBACK", doc.RootElement.GetProperty("cacheFallback").GetString());
    }

    [Fact]
    public void KnowledgeProvider_SanitizeInternalPath_BlocksEncodedBypassesControlCharsAndUnapprovedRoutes()
    {
        var kp = new TravelAssistantKnowledgeProvider();

        Assert.Equal("/search/flights?from=HYD&to=DEL", kp.SanitizeInternalPath("/search/flights?from=HYD&to=DEL"));
        Assert.Equal("/legal/privacy-policy", kp.SanitizeInternalPath("/legal/privacy-policy"));

        Assert.Null(kp.SanitizeInternalPath("/%2f%2fevil.com"));
        Assert.Null(kp.SanitizeInternalPath("/%5cevil.com"));
        Assert.Null(kp.SanitizeInternalPath("/search/buses/..%2fadmin"));
        Assert.Null(kp.SanitizeInternalPath("vbscript:msgbox(1)"));
        Assert.Null(kp.SanitizeInternalPath("vb%73cript:alert(1)"));
        Assert.Null(kp.SanitizeInternalPath("/search/buses\r\nX-Inject:1"));
        Assert.Null(kp.SanitizeInternalPath("/search/@evil.com"));
        Assert.Null(kp.SanitizeInternalPath("/unknown-unlisted-page"));
    }

    [Fact]
    public async Task VoiceAndSpeechProvider_ValidateRegionMimeTypeSizeAndTimeouts()
    {
        Assert.False(TravelAssistantSpeechProvider.IsValidRegion("eastus.evil.com/path"));
        Assert.True(TravelAssistantSpeechProvider.IsValidRegion("centralindia"));

        Assert.False(TravelAssistantSpeechProvider.TryNormalizeAudioMimeType("text/html", out _));
        Assert.True(TravelAssistantSpeechProvider.TryNormalizeAudioMimeType("audio/webm;codecs=opus", out var normMime));
        Assert.Equal("audio/webm", normMime);

        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var scopeProvider = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        settings.EnableVoice = true;
        settings.SpeechProvider = "Azure";
        settings.SpeechApiKey = "test-speech-key";
        settings.SpeechRegion = "centralindia";

        var slowHandler = new DelayedSpeechHttpHandler(TimeSpan.FromSeconds(10));
        using var speechHttp = new HttpClient(slowHandler);
        var speechProvider = new TravelAssistantSpeechProvider(
            speechHttp,
            Options.Create(settings),
            NullLogger<TravelAssistantSpeechProvider>.Instance);

        var assistant = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, settings,
            new FakeGeminiTravelAssistantClient((_, _, _) => Task.FromResult(new GeminiTurnResult { Success = true, Text = "ok" })),
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService(),
            speechProvider);

        var badMimeRes = await assistant.ProcessVoiceAsync(new TravelAssistantVoiceRequestDto
        {
            AudioBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
            AudioMimeType = "application/javascript"
        }, "guest:v1", null, "v1");
        Assert.False(badMimeRes.Success);
        Assert.Equal(400, badMimeRes.HttpStatusCode);
        Assert.Equal("INVALID_AUDIO_MIME_TYPE", badMimeRes.ErrorCode);

        var hugeAudio = Convert.ToBase64String(new byte[TravelAssistantSpeechProvider.MaxAudioBytes + 16]);
        var hugeRes = await assistant.ProcessVoiceAsync(new TravelAssistantVoiceRequestDto
        {
            AudioBase64 = hugeAudio,
            AudioMimeType = "audio/wav"
        }, "guest:v2", null, "v2");
        Assert.False(hugeRes.Success);
        Assert.Equal(413, hugeRes.HttpStatusCode);
        Assert.Equal("AUDIO_TOO_LARGE", hugeRes.ErrorCode);

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var cancelledStt = await speechProvider.TranscribeAsync(new byte[] { 1, 2, 3 }, "audio/wav", "en", cancelCts.Token);
        Assert.False(cancelledStt.Success);
        Assert.Equal("REQUEST_CANCELLED", cancelledStt.ErrorCode);
    }

    [Fact]
    public async Task DetailTools_HideInternalExceptionMessages_AndProduceHonestRuleAndHotelCards()
    {
        var settings = TravelAssistantTestHelper.CreateDefaultSettings();
        var session = new TravelAssistantSessionDto
        {
            TravelContext = new TravelAssistantTravelContextDto
            {
                ResultReferences = new Dictionary<string, StoredSupplierReferenceDto>
                {
                    ["flt_1"] = new() { ResultRef = "flt_1", Vertical = "flight", TraceId = "1001", ResultIndex = "OB1", DisplayTitle = "IndiGo", Origin = "HYD", Destination = "DEL" },
                    ["htl_1"] = new() { ResultRef = "htl_1", Vertical = "hotel", TraceId = "550011", ResultIndex = "H1", HotelCode = "1001", DisplayTitle = "Trident Hyderabad" }
                }
            }
        };

        var rulesTool = new GetFlightFareRulesTool(new ThrowingFlightService(), Options.Create(settings), NullLogger<GetFlightFareRulesTool>.Instance);
        using var fltArgs = JsonDocument.Parse("""{"resultRef":"flt_1"}""");
        var ruleErr = await rulesTool.ExecuteAsync(fltArgs.RootElement, session);
        Assert.False(ruleErr.Success);
        Assert.DoesNotContain("INTERNAL_DB_SECRET", ruleErr.SummaryForModel, StringComparison.OrdinalIgnoreCase);

        var okRulesTool = new GetFlightFareRulesTool(new FakeSrdvFlightService(), Options.Create(settings), NullLogger<GetFlightFareRulesTool>.Instance);
        var ruleOk = await okRulesTool.ExecuteAsync(fltArgs.RootElement, session);
        Assert.True(ruleOk.Success);
        var ruleCard = Assert.IsType<FlightFareRulesCardDto>(ruleOk.Data);
        Assert.Equal("SAVER", ruleCard.FareBasisCode);
        Assert.Contains(ruleCard.Rules, r => r.Contains("3000", StringComparison.Ordinal));

        var infoTool = new GetHotelInfoTool(new ThrowingHotelService(), Options.Create(settings), NullLogger<GetHotelInfoTool>.Instance);
        using var htlArgs = JsonDocument.Parse("""{"resultRef":"htl_1"}""");
        var infoErr = await infoTool.ExecuteAsync(htlArgs.RootElement, session);
        Assert.False(infoErr.Success);
        Assert.DoesNotContain("INTERNAL_HOTEL_PASSWORD", infoErr.SummaryForModel, StringComparison.OrdinalIgnoreCase);

        var okInfoTool = new GetHotelInfoTool(new FakeHotelService(), Options.Create(settings), NullLogger<GetHotelInfoTool>.Instance);
        var infoOk = await okInfoTool.ExecuteAsync(htlArgs.RootElement, session);
        Assert.True(infoOk.Success);
        var infoCard = Assert.IsType<HotelDetailsCardDto>(infoOk.Data);
        Assert.Equal("Lemon Tree Hitech", infoCard.HotelName);
        Assert.Contains("Free WiFi", infoCard.Facilities);
    }

    [Fact]
    public async Task AddTravelAssistantV2_StartupOptionsValidation_SucceedsWithoutOptionsValidationException()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddTravelAssistantV2(builder.Configuration);
        using var host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();
    }

    private sealed class DelayedSpeechHttpHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        public DelayedSpeechHttpHandler(TimeSpan delay) => _delay = delay;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ThrowingFlightService : ISrdvFlightService
    {
        public Task<string> AuthenticateAsync() => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<List<FlightOfferDto>> SearchFlightsAsync(string origin, string destination, DateTime departureDate, int adultCount = 1, int childCount = 0, int infantCount = 0) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> SearchFlightsRawAsync(AirSearchRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> RecheckSearchRawAsync(AirRecheckSearchRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetCalendarFareRawAsync(CalendarFareRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<FlightFareQuoteDto> GetFareQuoteAsync(string traceId, string resultIndex) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetFareQuoteRawAsync(AirFareQuoteRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetFareQuoteRawAsync(AirFareRuleRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetFareRuleRawAsync(AirFareRuleRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetSSRRawAsync(AirFareRuleRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> GetSeatMapRawAsync(AirFareRuleRequestDto request) => throw new InvalidOperationException("INTERNAL_DB_SECRET");
        public Task<string> TicketLCCRawAsync(TicketLCCRequestDto request) => throw new InvalidOperationException();
        public Task<string> HoldGDSRawAsync(HoldGDSRequestDto request) => throw new InvalidOperationException();
        public Task<string> TicketGDSRawAsync(TicketGDSRequestDto request) => throw new InvalidOperationException();
        public Task<string> GetBookingDetailsRawAsync(AirBookingDetailsRequestDto request) => throw new InvalidOperationException();
        public Task<string> GetBookingDetailsRawAsync(long traceId) => throw new InvalidOperationException();
        public Task<FlightBookingResponseDto> BookFlightAsync(FlightBookingRequestDto request) => throw new InvalidOperationException();
        public Task<FlightBookingResponseDto> TicketLccFlightAsync(FlightBookingRequestDto request) => throw new InvalidOperationException();
        public Task<FlightTicketResponseDto> TicketFlightAsync(string pnr, string bookingId) => throw new InvalidOperationException();
        public Task<string> SendChangeRequestRawAsync(SendChangeRequestDto request) => throw new InvalidOperationException();
        public Task<string> GetCancelStatusRawAsync(GetCancelStatusRequestDto request) => throw new InvalidOperationException();
        public Task<string> GetCancellationChargesRawAsync(GetCancellationChargesRequestDto request) => throw new InvalidOperationException();
        public Task<string> GetApiBalanceCheckRawAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException();
        public Task<string> GetApiBalanceLogRawAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException();
        public Task<BalanceResponseDto> GetApiBalanceCheckAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException();
        public Task<BalanceLogResponseDto> GetApiBalanceLogAsync(ApiBalanceRequestDto? request = null) => throw new InvalidOperationException();
    }

    private sealed class ThrowingHotelService : IHotelService
    {
        public Task<PickNBookHotelSearchResponseDto> SearchHotelsAsync(string cityCode, DateTime checkInDate, DateTime checkOutDate, int adults = 1, int rooms = 1, int children = 0, int[]? childAges = null, string preferredHotel = "", int minRating = 1, int maxRating = 5, string bookingMode = "5", string guestNationality = "IN") => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelSearchResponseDto> SearchHotelsMultiLevelAsync(SrdvHotelSearchRequestDto request) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelSearchResponseDto> RecheckSearchAsync(long traceId) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(string traceId, string resultIndex, string hotelCode) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelInfoResponseDto> GetHotelInfoAsync(HotelInfoRequestDto request) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(long traceId, string resultIndex) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelRoomResponseDto> GetHotelRoomAsync(HotelRoomRequestDto request) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<HotelOfferDto?> GetOfferDetailsAsync(string offerId) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookCityAutoSuggestResponseDto> CityAutoSuggestAsync(SrdvCityAutoSuggestRequestDto request, bool forceProbe = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookNearbyHotelResponseDto> GetNearbyHotelsAsync(SrdvNearbyHotelRequestDto request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<PickNBookHotelSearchResponseDto> SearchNearbyHotelsAsync(SrdvNearbyHotelSearchRequestDto request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("INTERNAL_HOTEL_PASSWORD");
        public Task<HotelBookingResponseDto> BookHotelAsync(string offerId, string guestName, string guestEmail, string guestPhone, string userId) => throw new InvalidOperationException();
        public Task<bool> CancelBookingAsync(HotelReservation reservation, string endUserIp) => throw new InvalidOperationException();
        public Task<PickNBookBalanceResponseDto> GetApiBalanceAsync(string endUserIp) => throw new InvalidOperationException();
        public Task<PickNBookBalanceLogResponseDto> GetApiBalanceLogAsync(string endUserIp) => throw new InvalidOperationException();
        public Task<PickNBookBlockRoomResponseDto> BlockRoomAsync(BlockRoomRequestDto request) => throw new InvalidOperationException();
        public Task<PickNBookBookRoomResponseDto> BookRoomAsync(HotelBookRequestDto request) => throw new InvalidOperationException();
        public Task<SendChangeResponseDto> CancelRoomAsync(HotelCancelRequestDto request) => throw new InvalidOperationException();
        public Task<BalanceResponseDto> GetBalanceAsync(BalanceRequestDto? request = null) => throw new InvalidOperationException();
        public Task<BalanceLogResponseDto> GetBalanceLogAsync(BalanceLogRequestDto? request = null) => throw new InvalidOperationException();
        public Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(long traceId) => throw new InvalidOperationException();
        public Task<HotelBookingDetailsResponseDto> GetBookingDetailsAsync(HotelBookingDetailsRequestDto request) => throw new InvalidOperationException();
        public Task<HotelCancelResponseDto> CancelBookingAsync(long traceId, string remarks) => throw new InvalidOperationException();
        public Task<HotelCancelResponseDto> CancelBookingAsync(HotelCancelBookingRequestDto request) => throw new InvalidOperationException();
    }
}
