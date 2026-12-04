using System;
using System.Collections.Generic;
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

public class ValidateCouponTool : ITravelAssistantTool
{
    private readonly AppDbContext _db;

    public ValidateCouponTool(AppDbContext db)
    {
        _db = db;
    }

    public string Name => "validate_coupon";
    public string Description => "Validate whether a specific promo/coupon code is active and calculate its discount amount for a bus, flight, or hotel fare.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["couponCode"] = new() { Type = Type.String, Description = "Coupon code to validate (e.g. FIRSTBUS, FLY200)." },
            ["serviceType"] = new() { Type = Type.String, Description = "Vertical: bus, flight, or hotel." },
            ["totalAmount"] = new() { Type = Type.Number, Description = "Booking subtotal in INR before discount." }
        },
        Required = new List<string> { "couponCode" }
    };

    public async Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var code = TravelAssistantToolHelpers.GetString(arguments, "couponCode").Trim().ToUpperInvariant();
        var serviceType = TravelAssistantToolHelpers.GetString(arguments, "serviceType").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(serviceType))
        {
            serviceType = session.ActiveVertical is "bus" or "flight" or "hotel" ? session.ActiveVertical : "bus";
        }

        var totalAmount = TravelAssistantToolHelpers.GetDecimal(arguments, "totalAmount") ?? 0m;
        if (string.IsNullOrWhiteSpace(code))
        {
            return TravelAssistantToolExecutionResult.Fail("COUPON_REQUIRED", "Coupon code is required.", serviceType);
        }

        var today = TravelAssistantToolHelpers.TodayIst();
        bool found = false;
        decimal val = 0m, minAmount = 0m;
        decimal? maxDiscount = null;
        string couponType = "Percentage";
        string message = "Coupon is valid.";
        string? matchedTitle = null;

        if (serviceType == "bus")
        {
            var c = await _db.BusCoupons.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CouponCode == code && x.Status == "Active", cancellationToken);
            if (c != null && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
            {
                found = true; val = c.Value; minAmount = c.MinBookingAmount; maxDiscount = c.MaxDiscountAmount;
                couponType = c.CouponType; message = c.Remark ?? message; matchedTitle = c.Title;
            }
        }
        else if (serviceType == "flight")
        {
            var c = await _db.FlightCoupons.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CouponCode == code && x.Status == "Active", cancellationToken);
            if (c != null && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
            {
                found = true; val = c.Value; minAmount = c.MinBookingAmount; maxDiscount = c.MaxDiscountAmount;
                couponType = c.CouponType; message = c.Remark ?? message; matchedTitle = c.Title;
            }
        }
        else if (serviceType == "hotel")
        {
            var c = await _db.HotelCoupons.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CouponCode == code && x.Status == "Active", cancellationToken);
            if (c != null && c.StartDate <= today && c.ExpiryDate >= today && (c.UseLimit == 0 || c.UsedCount < c.UseLimit))
            {
                found = true; val = c.Value; minAmount = c.MinBookingAmount; maxDiscount = c.MaxDiscountAmount;
                couponType = c.CouponType; message = c.Remark ?? message; matchedTitle = c.Title;
            }
        }

        if (!found)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                Vertical = serviceType,
                ResultType = "couponValidation",
                Data = new { isValid = false, couponCode = code, serviceType, message = $"Coupon '{code}' is not active or valid for {serviceType} bookings." },
                SummaryForModel = $"Coupon '{code}' is not active or valid for {serviceType} bookings right now."
            };
        }

        if (totalAmount > 0 && totalAmount < minAmount)
        {
            return new TravelAssistantToolExecutionResult
            {
                Success = true,
                Vertical = serviceType,
                ResultType = "couponValidation",
                Data = new { isValid = false, couponCode = code, serviceType, minBookingAmount = minAmount, message = $"Minimum booking amount of ₹{minAmount:N0} is required for {code}." },
                SummaryForModel = $"Coupon '{code}' requires a minimum booking amount of ₹{minAmount:N0}."
            };
        }

        var calcAmount = totalAmount > 0 ? totalAmount : Math.Max(minAmount, 1000m);
        var discount = couponType.Equals("Percentage", StringComparison.OrdinalIgnoreCase)
            ? Math.Round((calcAmount * val) / 100m, 2, MidpointRounding.AwayFromZero)
            : val;
        if (maxDiscount.HasValue && maxDiscount.Value > 0) discount = Math.Min(discount, maxDiscount.Value);
        discount = Math.Min(discount, calcAmount);

        var finalTotal = Math.Max(0m, calcAmount - discount);
        var payload = new
        {
            isValid = true,
            couponCode = code,
            title = matchedTitle ?? code,
            serviceType,
            discountAmount = discount,
            finalTotal,
            minBookingAmount = minAmount,
            message
        };

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = serviceType,
            ResultType = "couponValidation",
            Data = payload,
            SummaryForModel = totalAmount > 0
                ? $"Coupon {code} is valid for {serviceType}: saves ₹{discount:N0}, bringing total to ₹{finalTotal:N0}."
                : $"Coupon {code} is valid for {serviceType} (min booking ₹{minAmount:N0}, estimated discount ₹{discount:N0} on ₹{calcAmount:N0}).",
            StructuredPayloadForModel = payload
        };
    }
}
