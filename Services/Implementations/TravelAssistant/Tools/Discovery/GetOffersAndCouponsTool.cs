using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.EntityFrameworkCore;
using PickNBook.Api.Data;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;

public class GetOffersAndCouponsTool : ITravelAssistantTool
{
    private readonly AppDbContext _db;

    public GetOffersAndCouponsTool(AppDbContext db)
    {
        _db = db;
    }

    public string Name => "get_offers_and_coupons";
    public string Description => "Fetch currently active promo codes and discount coupons across buses, flights, or hotels, optionally filtered by bookingType or bookingAmount.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["bookingType"] = new() { Type = Type.String, Description = "Optional vertical: bus, flight, hotel, or all (default: all)." },
            ["bookingAmount"] = new() { Type = Type.Number, Description = "Optional subtotal in INR to check coupon eligibility and estimated savings." }
        }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var bookingType = TravelAssistantToolHelpers.GetString(arguments, "bookingType").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(bookingType)) bookingType = "all";
        var bookingAmount = TravelAssistantToolHelpers.GetDecimal(arguments, "bookingAmount") ?? 0m;
        var today = TravelAssistantToolHelpers.TodayIst();

        var offers = new List<CouponProjection>();

        if (bookingType is "bus" or "all")
        {
            var rows = await _db.BusCoupons.AsNoTracking()
                .Where(c => c.Status == "Active" && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
                .ToListAsync(cancellationToken);
            offers.AddRange(rows.Select(c => Project("bus", c.CouponCode, c.Title ?? c.CouponCode, c.Description ?? c.Remark, c.CouponType, c.Value, c.MaxDiscountAmount, c.MinBookingAmount, c.ExpiryDate, bookingAmount)));
        }

        if (bookingType is "flight" or "all")
        {
            var rows = await _db.FlightCoupons.AsNoTracking()
                .Where(c => c.Status == "Active" && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
                .ToListAsync(cancellationToken);
            offers.AddRange(rows.Select(c => Project("flight", c.CouponCode, c.Title ?? c.CouponCode, c.Description ?? c.Remark, c.CouponType, c.Value, c.MaxDiscountAmount, c.MinBookingAmount, c.ExpiryDate, bookingAmount)));
        }

        if (bookingType is "hotel" or "all")
        {
            var rows = await _db.HotelCoupons.AsNoTracking()
                .Where(c => c.Status == "Active" && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
                .ToListAsync(cancellationToken);
            offers.AddRange(rows.Select(c => Project("hotel", c.CouponCode, c.Title ?? c.CouponCode, c.Description ?? c.Remark, c.CouponType, c.Value, c.MaxDiscountAmount, c.MinBookingAmount, c.ExpiryDate, bookingAmount)));
        }

        var sorted = offers
            .OrderByDescending(o => o.Eligible)
            .ThenByDescending(o => o.EstimatedDiscountInr)
            .Take(8)
            .ToList();

        var cards = sorted.Select(o =>
        {
            var searchRoute = o.ServiceType switch
            {
                "flight" => "/search/flights",
                "hotel" => "/search/hotels",
                _ => "/search/buses"
            };
            var searchLabel = o.ServiceType switch
            {
                "flight" => "Search Flights",
                "hotel" => "Search Hotels",
                _ => "Search Buses"
            };

            return new TravelAssistantStructuredCardDto
            {
                CardType = "offer_coupon",
                Title = $"{o.Title} ({o.CouponCode})",
                Subtitle = $"{o.ServiceType.ToUpperInvariant()} · Valid till {o.ExpiryDate}",
                Data = new
                {
                    serviceType = o.ServiceType,
                    couponCode = o.CouponCode,
                    title = o.Title,
                    description = o.Description,
                    couponType = o.CouponType,
                    value = o.Value,
                    minBookingAmount = o.MinBookingAmount,
                    maxDiscountAmount = o.MaxDiscountAmount,
                    expiryDate = o.ExpiryDate,
                    eligible = o.Eligible,
                    estimatedDiscountInr = o.EstimatedDiscountInr
                },
                Actions = new List<TravelAssistantActionDto>
                {
                    new()
                    {
                        Type = "apply_coupon",
                        Label = "Check Eligibility",
                        Payload = new
                        {
                            couponCode = o.CouponCode,
                            serviceType = o.ServiceType,
                            totalAmount = bookingAmount > 0 ? bookingAmount : Math.Max(1000m, o.MinBookingAmount)
                        }
                    },
                    new()
                    {
                        Type = "navigate",
                        Label = searchLabel,
                        Route = searchRoute,
                        Vertical = o.ServiceType
                    }
                }
            };
        }).ToList();

        var summary = sorted.Count == 0
            ? $"No active coupons found for '{bookingType}' right now."
            : $"Found {sorted.Count} active Pick&Book coupons: " +
              string.Join("; ", sorted.Select(o => $"{o.CouponCode} ({o.ServiceType}, min ₹{o.MinBookingAmount:N0}, {(o.CouponType.Equals("Percentage", StringComparison.OrdinalIgnoreCase) ? $"{o.Value:0.#}% off" : $"₹{o.Value:N0} off")})"));

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = bookingType is "bus" or "flight" or "hotel" ? bookingType : "general",
            ResultType = "offers",
            Data = sorted,
            Cards = cards,
            SummaryForModel = summary,
            StructuredPayloadForModel = sorted,
            QuickReplies = new List<string> { "Search buses tomorrow", "Search flights tomorrow", "Search hotels this weekend" }
        };
    }

    private static CouponProjection Project(
        string serviceType,
        string code,
        string title,
        string? description,
        string couponType,
        decimal value,
        decimal? maxDiscountAmount,
        decimal minBookingAmount,
        DateOnly expiryDate,
        decimal bookingAmount)
    {
        var eligible = bookingAmount <= 0 || bookingAmount >= minBookingAmount;
        decimal estDiscount = 0m;
        if (bookingAmount > 0 && eligible)
        {
            estDiscount = couponType.Equals("Percentage", StringComparison.OrdinalIgnoreCase)
                ? Math.Round((bookingAmount * value) / 100m, 2, MidpointRounding.AwayFromZero)
                : value;
            if (maxDiscountAmount.HasValue && maxDiscountAmount.Value > 0)
            {
                estDiscount = Math.Min(estDiscount, maxDiscountAmount.Value);
            }
            estDiscount = Math.Min(estDiscount, bookingAmount);
        }

        return new CouponProjection
        {
            ServiceType = serviceType,
            CouponCode = code,
            Title = title,
            Description = description ?? "Applicable on eligible bookings.",
            CouponType = couponType,
            Value = value,
            MinBookingAmount = minBookingAmount,
            MaxDiscountAmount = maxDiscountAmount,
            ExpiryDate = expiryDate.ToString("yyyy-MM-dd"),
            Eligible = eligible,
            EstimatedDiscountInr = estDiscount
        };
    }

    private sealed class CouponProjection
    {
        public string ServiceType { get; set; } = string.Empty;
        public string CouponCode { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string CouponType { get; set; } = string.Empty;
        public decimal Value { get; set; }
        public decimal MinBookingAmount { get; set; }
        public decimal? MaxDiscountAmount { get; set; }
        public string ExpiryDate { get; set; } = string.Empty;
        public bool Eligible { get; set; }
        public decimal EstimatedDiscountInr { get; set; }
    }
}
