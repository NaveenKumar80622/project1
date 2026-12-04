using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using Microsoft.EntityFrameworkCore;
using PickNBook.Api.Data;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Models.Payments;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Booking;

public class CheckRefundStatusTool : ITravelAssistantTool
{
    private readonly AppDbContext _db;

    public CheckRefundStatusTool(AppDbContext db)
    {
        _db = db;
    }

    public string Name => "check_refund_status";
    public string Description => "Check the signed-in user's recent refund and payment statuses on Pick&Book (non-PII) using an optional booking reference.";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["bookingReference"] = new() { Type = Type.String, Description = "Optional booking reference or payment order ID to look up." }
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
                SummaryForModel = "The user must sign in before refund or payment details can be checked.",
                Cards = new List<TravelAssistantStructuredCardDto>
                {
                    new()
                    {
                        CardType = "support_escalation",
                        Title = "Login Required for Refund Status",
                        Subtitle = "Security Verification",
                        Data = new { message = "Please log in to securely check your Pick&Book cancellation refunds and payment status." },
                        Actions = new List<TravelAssistantActionDto>
                        {
                            new() { Type = "navigate", Label = "Login / Sign Up", Route = "/login?returnTo=/ask-ai", Vertical = "general" }
                        }
                    }
                }
            };
        }

        var userId = session.UserId.Value.ToString(CultureInfo.InvariantCulture);
        var reference = TravelAssistantToolHelpers.GetString(arguments, "bookingReference").Trim();

        var cancelQuery = _db.BookingCancellations.AsNoTracking().Where(c => c.UserId == userId);
        if (!string.IsNullOrWhiteSpace(reference))
        {
            cancelQuery = cancelQuery.Where(c => c.BookingReference == reference);
        }
        var cancellations = await cancelQuery.OrderByDescending(c => c.Id).Take(5).ToListAsync(cancellationToken);

        var payQuery = _db.Payments.AsNoTracking().Where(p => p.UserId == userId);
        if (!string.IsNullOrWhiteSpace(reference))
        {
            payQuery = payQuery.Where(p => p.PaymentReference == reference || p.CashfreeOrderId == reference);
        }
        var payments = await payQuery.OrderByDescending(p => p.Id).Take(5).ToListAsync(cancellationToken);

        var cards = new List<TravelAssistantStructuredCardDto>();

        foreach (var c in cancellations)
        {
            var route = c.BookingType?.ToLowerInvariant() switch
            {
                "bus" => "/dashboard/bus-bookings",
                "hotel" => "/dashboard/hotel-bookings",
                _ => "/dashboard/flight-bookings"
            };

            cards.Add(new TravelAssistantStructuredCardDto
            {
                CardType = "refund_status",
                Title = $"Refund · {c.BookingReference}",
                Subtitle = $"{c.BookingType} Cancellation",
                Data = new
                {
                    bookingReference = c.BookingReference,
                    bookingType = c.BookingType,
                    refundAmount = c.CustomerRefundAmount,
                    cancellationCharge = c.SupplierCancellationCharge,
                    refundStatus = c.RefundStatus ?? c.Status,
                    initiatedAtUtc = c.CreatedAtUtc,
                    transactionReference = c.CashfreeRefundId ?? c.SupplierCancelId
                },
                Actions = new List<TravelAssistantActionDto>
                {
                    new() { Type = "navigate", Label = "Open Dashboard", Route = route, Vertical = "general" }
                }
            });
        }

        foreach (var p in payments)
        {
            cards.Add(new TravelAssistantStructuredCardDto
            {
                CardType = "payment_summary",
                Title = $"Payment · {p.PaymentReference}",
                Subtitle = $"{p.BookingType} · {p.Status}",
                Data = new
                {
                    orderId = p.CashfreeOrderId,
                    paymentReference = p.PaymentReference,
                    bookingType = p.BookingType,
                    totalAmount = p.TotalAmount,
                    walletUsed = p.WalletUsedAmount,
                    gatewayPaid = p.GatewayPaidAmount,
                    paymentStatus = p.Status,
                    fulfillmentStatus = p.FulfillmentStatus,
                    failureReason = p.FailureReason,
                    canRetry = string.Equals(p.Status, PaymentStatus.Failed, StringComparison.OrdinalIgnoreCase)
                },
                Actions = new List<TravelAssistantActionDto>
                {
                    new() { Type = "navigate", Label = "Check Account Statement", Route = "/dashboard/account-statement", Vertical = "general" }
                }
            });
        }

        var summary = (cancellations.Count == 0 && payments.Count == 0)
            ? (string.IsNullOrWhiteSpace(reference)
                ? "No recent cancellation refunds or payment records were found for your account."
                : $"No refund or payment record matched reference '{reference}'.")
            : $"Found {cancellations.Count} refund record(s) and {payments.Count} recent payment(s). " +
              string.Join("; ", cancellations.Select(c => $"Ref {c.BookingReference} ({c.BookingType}): {c.RefundStatus ?? c.Status}, refund ₹{c.CustomerRefundAmount:N0}"));

        return new TravelAssistantToolExecutionResult
        {
            Success = true,
            Vertical = "general",
            ResultType = "refundStatus",
            Data = new { cancellationsCount = cancellations.Count, paymentsCount = payments.Count },
            Cards = cards.Take(6).ToList(),
            SummaryForModel = summary,
            StructuredPayloadForModel = new
            {
                cancellations = cancellations.Select(c => new { c.BookingReference, c.BookingType, c.CustomerRefundAmount, status = c.RefundStatus ?? c.Status }),
                payments = payments.Select(p => new { p.PaymentReference, p.BookingType, p.TotalAmount, p.Status, p.FulfillmentStatus })
            }
        };
    }
}
