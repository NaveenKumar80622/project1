using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Booking;

public class GetMyBookingsTool : ITravelAssistantTool
{
    private readonly IBookingHistoryService _bookingHistory;

    public GetMyBookingsTool(IBookingHistoryService bookingHistory)
    {
        _bookingHistory = bookingHistory;
    }

    public string Name => "get_my_bookings";
    public string Description => "Fetch the signed-in user's Pick&Book bookings across buses, flights, or hotels (strictly non-PII summary) with links to manage, download tickets, or cancel in the dashboard. Never attempts automatic cancellation.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["bookingType"] = new() { Type = Type.String, Description = "Optional filter: all, bus, flight, or hotel (default: all)." },
            ["statusFilter"] = new() { Type = Type.String, Description = "Optional status filter: all, upcoming, today, completed, cancelled." },
            ["query"] = new() { Type = Type.String, Description = "Optional route city or booking reference keyword." }
        }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        if (!session.UserId.HasValue || session.UserId.Value <= 0)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                Vertical = "general",
                ResultType = "authRequired",
                SummaryForModel = "The user is not signed in. Politely tell them to sign in on Pick&Book so they can securely view their bookings, download tickets, or track refunds.",
                Cards = new List<TravelAssistantStructuredCardDto>
                {
                    new()
                    {
                        CardType = "support_escalation",
                        Title = "Login Required to View Bookings",
                        Subtitle = "Account Verification",
                        Data = new { message = "Please sign in to securely view your Pick&Book bookings, download vouchers, or manage cancellations." },
                        Actions = new List<TravelAssistantActionDto>
                        {
                            new() { Type = "navigate", Label = "Login / Sign Up", Route = "/login?returnTo=/ask-ai", Vertical = "general" }
                        }
                    }
                },
                Actions = new List<TravelAssistantActionDto>
                {
                    new() { Type = "navigate", Label = "Login / Sign Up", Route = "/login?returnTo=/ask-ai", Vertical = "general" }
                }
            };
        }

        var bookingType = TravelAssistantToolHelpers.GetString(arguments, "bookingType").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(bookingType) || bookingType == "all") bookingType = "all";

        var statusFilter = TravelAssistantToolHelpers.GetString(arguments, "statusFilter").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(statusFilter)) statusFilter = "all";

        var query = TravelAssistantToolHelpers.GetString(arguments, "query").Trim();

        var serviceArg = bookingType is "bus" or "flight" or "hotel"
            ? char.ToUpperInvariant(bookingType[0]) + bookingType[1..]
            : null;

        var userIdStr = session.UserId.Value.ToString(CultureInfo.InvariantCulture);
        var rawItems = await _bookingHistory.GetBookingHistoryAsync(userIdStr, serviceArg);
        var todayIst = TravelAssistantToolHelpers.TodayIst();

        var mapped = rawItems.Select(item =>
        {
            var tType = (item.TripType ?? "Bus").Trim();
            var tLower = tType.ToLowerInvariant();
            var rawStatus = (item.Status ?? "Confirmed").Trim();
            var statusLower = rawStatus.ToLowerInvariant();
            var travelDay = DateOnly.FromDateTime(item.OriginalDate);

            var categoryStatus = statusLower.Contains("cancel")
                ? "Cancelled"
                : statusLower.Contains("fail")
                    ? "Payment Failed"
                    : statusLower.Contains("pend")
                        ? "Pending"
                        : travelDay == todayIst
                            ? "Today"
                            : travelDay > todayIst
                                ? "Upcoming"
                                : "Completed";

            var manageRoute = tLower switch
            {
                "bus" => "/dashboard/bus-bookings",
                "hotel" => "/dashboard/hotel-bookings",
                _ => "/dashboard/flight-bookings"
            };
            var cancelRoute = tLower switch
            {
                "bus" => "/dashboard/bus-cancel",
                "flight" => "/dashboard/flight-cancel",
                _ => manageRoute
            };

            return new NonPiiBookingItem
            {
                BookingId = item.BookingId,
                BookingType = tType,
                BookingReference = item.BookingReference,
                RouteOrTitle = string.IsNullOrWhiteSpace(item.To) ? item.From : $"{item.From} → {item.To}",
                Subtitle = item.Note,
                FromLocation = item.From,
                ToLocation = item.To,
                TravelDateFormatted = item.Date,
                TravelTime = item.Time,
                RawStatus = rawStatus,
                CategoryStatus = categoryStatus,
                IsToday = categoryStatus == "Today",
                IsUpcoming = categoryStatus == "Upcoming",
                IsCompleted = categoryStatus == "Completed",
                IsCancelled = categoryStatus == "Cancelled",
                ManageRoute = manageRoute,
                CancelRoute = cancelRoute,
                CtaLabel = string.IsNullOrWhiteSpace(item.CtaLabel) ? "Manage Booking" : item.CtaLabel
            };
        }).ToList();

        var summary = new
        {
            totalBookings = mapped.Count,
            upcomingCount = mapped.Count(b => b.IsUpcoming),
            completedCount = mapped.Count(b => b.IsCompleted),
            cancelledCount = mapped.Count(b => b.IsCancelled),
            todayCount = mapped.Count(b => b.IsToday),
            busCount = mapped.Count(b => b.BookingType.Equals("Bus", StringComparison.OrdinalIgnoreCase)),
            flightCount = mapped.Count(b => b.BookingType.Equals("Flight", StringComparison.OrdinalIgnoreCase)),
            hotelCount = mapped.Count(b => b.BookingType.Equals("Hotel", StringComparison.OrdinalIgnoreCase)),
            cancellationEligibleCount = mapped.Count(b => b.IsUpcoming || b.IsToday)
        };

        IEnumerable<NonPiiBookingItem> filtered = mapped;
        if (statusFilter is "upcoming" or "today" or "completed" or "cancelled")
        {
            filtered = filtered.Where(b => b.CategoryStatus.Equals(statusFilter, StringComparison.OrdinalIgnoreCase));
        }
        else if (statusFilter == "cancellation_eligible")
        {
            filtered = filtered.Where(b => b.IsUpcoming || b.IsToday);
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(b =>
                b.BookingReference.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                b.RouteOrTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                b.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var resultList = filtered.Take(20).ToList();

        var card = new TravelAssistantStructuredCardDto
        {
            CardType = "booking_history",
            Title = "My Pick&Book Bookings",
            Subtitle = $"{resultList.Count} matching booking(s) shown ({summary.totalBookings} total)",
            Data = new
            {
                activeType = bookingType,
                activeStatus = statusFilter,
                activeQuery = query,
                summary,
                bookings = resultList.Select(b => new
                {
                    bookingId = b.BookingId,
                    bookingType = b.BookingType,
                    bookingReference = b.BookingReference,
                    routeOrTitle = b.RouteOrTitle,
                    subtitle = b.Subtitle,
                    fromLocation = b.FromLocation,
                    toLocation = b.ToLocation,
                    travelDateFormatted = b.TravelDateFormatted,
                    travelTime = b.TravelTime,
                    rawStatus = b.RawStatus,
                    categoryStatus = b.CategoryStatus,
                    isToday = b.IsToday,
                    isUpcoming = b.IsUpcoming,
                    isCompleted = b.IsCompleted,
                    isCancelled = b.IsCancelled,
                    manageRoute = b.ManageRoute,
                    cancelRoute = b.CancelRoute,
                    ctaLabel = b.CtaLabel
                }).ToList()
            },
            Actions = new List<TravelAssistantActionDto>
            {
                new() { Type = "navigate", Label = "Bus Bookings", Route = "/dashboard/bus-bookings", Vertical = "bus" },
                new() { Type = "navigate", Label = "Flight Bookings", Route = "/dashboard/flight-bookings", Vertical = "flight" },
                new() { Type = "navigate", Label = "Hotel Bookings", Route = "/dashboard/hotel-bookings", Vertical = "hotel" }
            }
        };

        var summaryText = resultList.Count == 0
            ? $"You have {summary.totalBookings} bookings on Pick&Book, and none matched the filter ({bookingType}/{statusFilter})."
            : $"Showing {resultList.Count} bookings: " +
              string.Join("; ", resultList.Take(6).Select(b => $"{b.BookingType} {b.BookingReference}: {b.RouteOrTitle} on {b.TravelDateFormatted} ({b.CategoryStatus})")) +
              ". Open your Bookings dashboard to download tickets or cancel a trip.";

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = bookingType is "bus" or "flight" or "hotel" ? bookingType : "general",
            ResultType = "bookingHistory",
            Data = resultList,
            Cards = new List<TravelAssistantStructuredCardDto> { card },
            SummaryForModel = summaryText,
            StructuredPayloadForModel = new { summary, count = resultList.Count },
            QuickReplies = new List<string> { "Check my refund status", "View upcoming bookings", "How do cancellations work?" }
        };
    }

    private sealed class NonPiiBookingItem
    {
        public int BookingId { get; set; }
        public string BookingType { get; set; } = string.Empty;
        public string BookingReference { get; set; } = string.Empty;
        public string RouteOrTitle { get; set; } = string.Empty;
        public string Subtitle { get; set; } = string.Empty;
        public string FromLocation { get; set; } = string.Empty;
        public string ToLocation { get; set; } = string.Empty;
        public string TravelDateFormatted { get; set; } = string.Empty;
        public string TravelTime { get; set; } = string.Empty;
        public string RawStatus { get; set; } = string.Empty;
        public string CategoryStatus { get; set; } = string.Empty;
        public bool IsToday { get; set; }
        public bool IsUpcoming { get; set; }
        public bool IsCompleted { get; set; }
        public bool IsCancelled { get; set; }
        public string ManageRoute { get; set; } = string.Empty;
        public string CancelRoute { get; set; } = string.Empty;
        public string CtaLabel { get; set; } = string.Empty;
    }
}
