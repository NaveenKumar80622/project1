using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PickNBook.Api.Controllers.Public;
using PickNBook.Api.Models;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Models.Entities;
using PickNBook.Api.Services.Implementations.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Booking;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;
using PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Navigation;
using PickNBook.Api.Services.Interfaces;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Xunit;

namespace PickNBook.Api.Tests.Unit;

public class TravelAssistantPhase4And5SecurityTests
{
    [Fact]
    public async Task BuildTravelNavigationTool_BuildsValidatedUrlsPreservingQueryCriteria()
    {
        var knowledge = new TravelAssistantKnowledgeProvider();
        var navTool = new BuildTravelNavigationTool(knowledge);

        var busSession = new TravelAssistantSessionDto
        {
            ActiveVertical = "bus",
            Origin = "Hyderabad",
            Destination = "Bengaluru",
            TravelDate = "2026-12-04",
            TravelContext = new TravelAssistantTravelContextDto
            {
                ResultReferences = new Dictionary<string, StoredSupplierReferenceDto>
                {
                    ["bus_1"] = new()
                    {
                        ResultRef = "bus_1",
                        Vertical = "bus",
                        Origin = "Hyderabad",
                        Destination = "Bengaluru",
                        OriginId = "9",
                        DestinationId = "4",
                        TravelDate = "2026-12-04",
                        DisplayTitle = "Orange Travels"
                    }
                }
            }
        };

        using var busArgs = JsonDocument.Parse("""{"vertical":"bus","resultRef":"bus_1"}""");
        var busRes = await navTool.ExecuteAsync(busArgs.RootElement, busSession);
        Assert.True(busRes.Success);
        var busRoute = busRes.Actions[0].Route;
        Assert.StartsWith("/search/buses?", busRoute, StringComparison.Ordinal);
        Assert.Contains("source=Hyderabad", busRoute, StringComparison.Ordinal);
        Assert.Contains("destination=Bengaluru", busRoute, StringComparison.Ordinal);
        Assert.Contains("departureDate=2026-12-04", busRoute, StringComparison.Ordinal);
        Assert.Contains("selectionRef=bus_1", busRoute, StringComparison.Ordinal);

        var flightSession = new TravelAssistantSessionDto
        {
            ActiveVertical = "flight",
            Origin = "HYD",
            Destination = "DEL",
            TravelDate = "2026-12-10",
            ReturnDate = "2026-12-15",
            Adults = 2,
            Children = 1
        };
        using var fltArgs = JsonDocument.Parse("""{"vertical":"flight"}""");
        var fltRes = await navTool.ExecuteAsync(fltArgs.RootElement, flightSession);
        var fltRoute = fltRes.Actions[0].Route;
        Assert.StartsWith("/search/flights?", fltRoute, StringComparison.Ordinal);
        Assert.Contains("tripType=twoway", fltRoute, StringComparison.Ordinal);
        Assert.Contains("returnDate=2026-12-15", fltRoute, StringComparison.Ordinal);
        Assert.Contains("2%20Adults", fltRoute, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example.com/phish")]
    [InlineData("//evil.example.com/steal")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("/admin/users")]
    [InlineData("/b2b/wallet")]
    [InlineData("/agent/markup")]
    [InlineData("/api/BusBookings/book")]
    [InlineData("/payment/cashfree/return")]
    [InlineData("/\\evil.com")]
    [InlineData("/search/buses?token=secret&traceId=123")]
    public void KnowledgeProvider_SanitizeInternalPath_RejectsOrStripsDangerousTargets(string rawTarget)
    {
        var knowledge = new TravelAssistantKnowledgeProvider();
        var sanitized = knowledge.SanitizeInternalPath(rawTarget);

        if (rawTarget.StartsWith("/search/buses?", StringComparison.Ordinal))
        {
            Assert.NotNull(sanitized);
            Assert.DoesNotContain("token=", sanitized!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("traceId=", sanitized!, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Null(sanitized);
        }
    }

    [Fact]
    public void SafetyService_RedactsSecretsAndStripsUnsafeActionLinks()
    {
        var safety = new TravelAssistantSafetyService();
        var knowledge = new TravelAssistantKnowledgeProvider();
        var response = new TravelAssistantResponseDto
        {
            Reply = "Key is AIzaSyFakeKey1234567890123456789 and cfsk_test_secret123456 and Password=MyDbPassword;",
            Actions = new List<TravelAssistantActionDto>
            {
                new() { Label = "Evil", Route = "https://attacker.tld/steal" },
                new() { Label = "Admin", Route = "/admin/settings" },
                new() { Label = "Valid", Route = "/search/buses?source=Hyderabad&destination=Bengaluru" }
            }
        };

        safety.SanitizeResponse(response, knowledge, "MyCustomConfiguredSecret999");

        Assert.DoesNotContain("AIzaSyFakeKey", response.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("cfsk_test_secret123456", response.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("MyDbPassword", response.Reply, StringComparison.Ordinal);
        var validOnly = Assert.Single(response.Actions);
        Assert.StartsWith("/search/buses", validOnly.Route, StringComparison.Ordinal);
    }

    [Fact]
    public void SecurityAudit_NoForbiddenTransactionToolsOrBookingDependenciesExistInTravelAssistant()
    {
        var forbiddenNames = new[]
        {
            "BookBusTool",
            "BookFlightTool",
            "BookHotelTool",
            "BlockBusSeatTool",
            "BlockHotelRoomTool",
            "CreateBookingTool",
            "CreatePaymentTool",
            "CancelBookingTool",
            "ProcessRefundTool",
            "TicketLccTool"
        };

        var apiAssembly = typeof(TravelAssistantController).Assembly;
        var assistantTypes = apiAssembly.GetTypes()
            .Where(t => (t.Namespace?.Contains("TravelAssistant", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        t == typeof(TravelAssistantController))
            .ToList();

        Assert.NotEmpty(assistantTypes);

        foreach (var forbidden in forbiddenNames)
        {
            Assert.DoesNotContain(assistantTypes, t => t.Name.Equals(forbidden, StringComparison.OrdinalIgnoreCase));
        }

        // Verify no TravelAssistant class depends on Cashfree or booking/cancellation services
        var forbiddenDependencyFragments = new[] { "Cashfree", "BusBooking", "FlightBooking", "HotelBooking", "Refund" };
        foreach (var type in assistantTypes)
        {
            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var param in ctor.GetParameters())
                {
                    var pTypeName = param.ParameterType.Name;
                    foreach (var frag in forbiddenDependencyFragments)
                    {
                        Assert.DoesNotContain(frag, pTypeName, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData("हैदराबाद से बैंगलोर के लिए बस दिखाओ", "hi")]
    [InlineData("హైదరాబాద్ నుండి బెంగళూరుకు బస్సులు చూపించు", "te")]
    [InlineData("ஹைதராபாத்திலிருந்து பெங்களூருக்கு பஸ் தேடு", "ta")]
    [InlineData("ಹೈದರಾಬಾದ್‌ನಿಂದ ಬೆಂಗಳೂರಿಗೆ ಬಸ್ ಹುಡುಕಿ", "kn")]
    public async Task MultilingualSupport_DetectsAndPersistsIndicLanguages(string query, string expectedLang)
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var settings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        var gemini = new FakeGeminiTravelAssistantClient((req, _, _) =>
        {
            Assert.Contains($"Customer preferred language code: {expectedLang}", req.SystemInstruction, StringComparison.Ordinal);
            return Task.FromResult(new GeminiTurnResult
            {
                Success = true,
                Text = $"[{expectedLang}] Orange Travels 19:30 Hyderabad -> Bengaluru"
            });
        });

        var service = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, settings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService());

        var res = await service.SendMessageAsync(
            new TravelAssistantRequestDto { Message = query },
            $"guest:lang_{expectedLang}", null, $"lang_{expectedLang}");

        Assert.True(res.Success);
        Assert.Equal(expectedLang, res.Language);
        Assert.Contains("Orange Travels", res.Reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoiceEndpoints_HandleDisabledMissingCredentialsAndWebSpeechTranscript()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        // 1. Voice disabled -> 503 VOICE_DISABLED
        var disabledVoiceSettings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        disabledVoiceSettings.EnableVoice = false;
        var gemini = new FakeGeminiTravelAssistantClient((_, _, _) =>
            Task.FromResult(new GeminiTurnResult { Success = true, Text = "Voice search handled cleanly." }));

        var disabledSvc = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, disabledVoiceSettings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService());

        var v1 = await disabledSvc.ProcessVoiceAsync(
            new TravelAssistantVoiceRequestDto { Transcript = "Search buses" },
            "guest:voice1", null, "voice1");
        Assert.False(v1.Success);
        Assert.Equal(503, v1.HttpStatusCode);
        Assert.Equal("VOICE_DISABLED", v1.ErrorCode);

        // 2. Voice enabled, audio upload without server speech credentials -> 503 SPEECH_PROVIDER_NOT_CONFIGURED
        var voiceSettings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        voiceSettings.EnableVoice = true;
        var enabledSvc = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, voiceSettings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService(),
            new UnconfiguredSpeechProvider());

        var v2 = await enabledSvc.ProcessVoiceAsync(
            new TravelAssistantVoiceRequestDto { AudioBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }) },
            "guest:voice2", null, "voice2");
        Assert.False(v2.Success);
        Assert.Equal(503, v2.HttpStatusCode);
        Assert.Equal("SPEECH_PROVIDER_NOT_CONFIGURED", v2.ErrorCode);

        // 3. Web Speech API transcript works without server STT credentials and logs non-PII analytics
        var v3 = await enabledSvc.ProcessVoiceAsync(
            new TravelAssistantVoiceRequestDto { Transcript = "Show flights from HYD to DEL", Language = "en" },
            "guest:voice3", null, "voice3");
        Assert.True(v3.Success);
        Assert.NotNull(v3.AssistantResponse);
        Assert.True(await db.TravelAssistantAnalyticsEvents.AnyAsync(e => e.EventType == "voice_request" && e.Success));
    }

    [Fact]
    public async Task FaqAndAnalytics_ReturnGuidanceAndRecordSafeNonPiiEvents()
    {
        var (db, provider, busCache) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var knowledge = new TravelAssistantKnowledgeProvider();
        var faqTool = new SearchTravelFaqTool(knowledge);
        using var faqArgs = JsonDocument.Parse("""{"query":"How do I print my ticket or request a refund?"}""");
        var faqRes = await faqTool.ExecuteAsync(faqArgs.RootElement, new TravelAssistantSessionDto());

        Assert.True(faqRes.Success);
        Assert.Equal("faq", faqRes.ResultType);
        Assert.Contains(faqRes.Actions, a => a.Route == "/print-ticket");

        var settings = TravelAssistantTestHelper.CreateDefaultSettings(enabled: true);
        var gemini = new FakeGeminiTravelAssistantClient((_, _, _) => Task.FromResult(new GeminiTurnResult { Success = true, Text = "ok" }));
        var svc = TravelAssistantPhase1Tests.BuildService(
            db, provider, busCache, settings, gemini,
            new FakeSrdvBusService(), new FakeSrdvFlightService(), new FakeHotelService());

        await svc.RecordAnalyticsClickAsync(new TravelAssistantAnalyticsClickDto
        {
            EventType = "navigation_handoff",
            Vertical = "bus",
            ResultRef = "bus_1",
            TargetRoute = "https://evil.example.com/should-be-dropped",
            Language = "en"
        }, "guest:analytics1");

        var evt = await db.TravelAssistantAnalyticsEvents.SingleAsync(e => e.EventType == "navigation_handoff");
        Assert.Equal("bus", evt.Vertical);
        Assert.DoesNotContain("evil.example.com", evt.MetadataJson ?? "", StringComparison.OrdinalIgnoreCase);

        var safety = new TravelAssistantSafetyService();
        var sanitized = new TravelAssistantResponseDto
        {
            Reply = "Continue on https://www.picknbook.com/search/buses or [Search Buses](javascript:void(0))",
            QuickReplies = new() { "Find AC sleeper buses from Hyderabad to Bangalore tomorrow evening under 1000" }
        };
        safety.SanitizeResponse(sanitized, knowledge);
        Assert.Contains("https://picknbook.in/search/buses", sanitized.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("picknbook.com", sanitized.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", sanitized.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Find AC sleeper buses from Hyderabad to Bangalore tomorrow evening under 1000", sanitized.QuickReplies[0]);

        var hugeJson = "{\"ApiToken\":\"secret123\",\"Result\":[" + string.Join(",", Enumerable.Repeat("{\"Name\":\"Hotel Test\",\"Price\":2500}", 25000)) + "]}";
        var masked = PickNBook.Api.Infrastructure.Logging.DataMaskingHelper.MaskPayload(hugeJson, 10000);
        Assert.Contains("***MASKED***", masked, StringComparison.Ordinal);
        Assert.Contains("TRUNCATED", masked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskAiPortedFeatures_CouponsBookingsRefundsMapsAndMultilingualNormalization_WorkSecurely()
    {
        var (db, provider, _) = await TravelAssistantTestHelper.CreateTestEnvironmentAsync();
        await using var _ = provider;

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        db.BusCoupons.Add(new BusCoupon
        {
            CouponCode = "BUS100",
            Title = "Save Rs 100",
            CouponType = "Fixed",
            Value = 100m,
            MinBookingAmount = 500m,
            StartDate = today.AddDays(-1),
            ExpiryDate = today.AddDays(30),
            Status = "Active"
        });
        db.BookingCancellations.Add(new BookingCancellation
        {
            BookingReference = "PNBBUS998",
            BookingType = "Bus",
            PaymentId = 10,
            UserId = "42",
            CustomerRefundAmount = 850m,
            SupplierCancellationCharge = 150m,
            RefundStatus = "Processed",
            Status = "Refunded",
            CashfreeRefundId = "CF_REF_998"
        });
        await db.SaveChangesAsync();

        // 1. Offers & Coupon Validation tools
        var offersTool = new GetOffersAndCouponsTool(db);
        using var offersArgs = JsonDocument.Parse("""{"bookingType":"bus","bookingAmount":1200}""");
        var offersRes = await offersTool.ExecuteAsync(offersArgs.RootElement, new TravelAssistantSessionDto());
        Assert.True(offersRes.Success);
        Assert.Single(offersRes.Cards);
        Assert.Equal("offer_coupon", offersRes.Cards[0].CardType);

        var validateTool = new ValidateCouponTool(db);
        using var valArgs = JsonDocument.Parse("""{"couponCode":"BUS100","serviceType":"bus","totalAmount":1200}""");
        var valRes = await validateTool.ExecuteAsync(valArgs.RootElement, new TravelAssistantSessionDto());
        Assert.True(valRes.Success);
        Assert.Contains("100", valRes.SummaryForModel);

        // 2. Bookings tool: guest prompt to login vs authenticated non-PII bookings
        var historyFake = new FakeBookingHistoryService
        {
            Items = new List<BookingHistoryDto>
            {
                new()
                {
                    BookingId = 7,
                    BookingReference = "PNBBUS777",
                    TripType = "Bus",
                    From = "Hyderabad",
                    To = "Bengaluru",
                    Date = "2026-12-10",
                    Time = "21:30",
                    Status = "Confirmed",
                    Note = "Orange Travels",
                    OriginalDate = DateTime.UtcNow.AddDays(5)
                }
            }
        };
        var bookingsTool = new GetMyBookingsTool(historyFake);
        using var emptyArgs = JsonDocument.Parse("{}");
        var guestBookings = await bookingsTool.ExecuteAsync(emptyArgs.RootElement, new TravelAssistantSessionDto { UserId = null });
        Assert.Equal("authRequired", guestBookings.ResultType);
        Assert.Equal("support_escalation", guestBookings.Cards[0].CardType);

        var userBookings = await bookingsTool.ExecuteAsync(emptyArgs.RootElement, new TravelAssistantSessionDto { UserId = 42 });
        Assert.Equal("bookingHistory", userBookings.ResultType);
        Assert.Equal("booking_history", userBookings.Cards[0].CardType);
        Assert.Contains("PNBBUS777", userBookings.SummaryForModel);
        Assert.DoesNotContain("@", userBookings.SummaryForModel);

        // 3. Refund status tool
        var refundTool = new CheckRefundStatusTool(db);
        using var refArgs = JsonDocument.Parse("""{"bookingReference":"PNBBUS998"}""");
        var refundRes = await refundTool.ExecuteAsync(refArgs.RootElement, new TravelAssistantSessionDto { UserId = 42 });
        Assert.True(refundRes.Success);
        Assert.Equal("refund_status", refundRes.Cards[0].CardType);
        Assert.Contains("850", refundRes.SummaryForModel);

        // 4. Nearby Places & Itinerary + Google Maps URL safety guard
        var fakePlaces = new FakeTravelAssistantPlacesService();
        var nearbyTool = new FindNearbyPlacesTool(fakePlaces);
        using var nearArgs = JsonDocument.Parse("""{"destination":"Mysore","radiusKm":10}""");
        var nearRes = await nearbyTool.ExecuteAsync(nearArgs.RootElement, new TravelAssistantSessionDto());
        Assert.True(nearRes.Success);
        Assert.Equal("nearby_place", nearRes.Cards[0].CardType);

        var itinTool = new PlanTripItineraryTool(fakePlaces);
        using var itinArgs = JsonDocument.Parse("""{"destination":"Mysore","days":2,"budgetInr":15000}""");
        var itinRes = await itinTool.ExecuteAsync(itinArgs.RootElement, new TravelAssistantSessionDto());
        Assert.True(itinRes.Success);
        Assert.Equal("itinerary", itinRes.Cards[0].CardType);

        var knowledge = new TravelAssistantKnowledgeProvider();
        Assert.True(knowledge.IsSafeExternalMapUrl("https://www.google.com/maps/dir/?api=1&destination=12.30,76.65"));
        Assert.False(knowledge.IsSafeExternalMapUrl("https://evil.example.com/maps"));

        var safety = new TravelAssistantSafetyService();
        var unsafeCards = new TravelAssistantResponseDto
        {
            Reply = "Nearby place",
            Cards = new List<TravelAssistantStructuredCardDto>
            {
                new()
                {
                    CardType = "nearby_place",
                    Title = "Palace",
                    Actions = new List<TravelAssistantActionDto>
                    {
                        new() { Type = "open_map", Label = "Safe Map", Route = "https://www.google.com/maps/dir/?api=1&destination=12.3,76.6" },
                        new() { Type = "open_map", Label = "Bad Map", Route = "https://evil.example.com/phish" }
                    }
                }
            }
        };
        safety.SanitizeResponse(unsafeCards, knowledge);
        Assert.Single(unsafeCards.Cards[0].Actions);
        Assert.Equal("Safe Map", unsafeCards.Cards[0].Actions[0].Label);

        // 5. Multilingual normalization for Tenglish / Hinglish queries
        var norm = TravelAssistantSafetyService.NormalizeColloquialTravelQuery("Hyderabad nunchi repu takkuva rate bus");
        Assert.Contains("from", norm);
        Assert.Contains("tomorrow", norm);
        Assert.Contains("cheapest", norm);
    }
}
