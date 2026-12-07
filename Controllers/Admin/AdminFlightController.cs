using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.DTOs;        

using PickNBook.Api.Services;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PickNBook.Api.Helpers;
using PickNBook.Api.Models.Entities;
using PickNBook.Api.Models.Payments;
using PickNBook.Api.Extensions;
using System.IO;

namespace PickNBook.Api.Controllers
{
    [ApiController]
    [Route("api/admin/flight")]
    public class AdminFlightController(
        AppDbContext dbContext,
        ISrdvFlightService srdvFlightService,
        ILogger<AdminFlightController> logger,
        ITicketPdfService? ticketPdfService = null,
        PickNBook.Api.Services.Interfaces.IRefundRouterService? refundRouter = null) : AdminApiController
    {
        private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
        private static readonly string[] AllowedDiscountTypes = ["Percentage", "Fixed"];

        [HttpGet("bookings")]
        public async Task<IActionResult> GetBookingList(
            [FromQuery] string? status,
            [FromQuery] string? pnr,
            [FromQuery] string? passengerPhone,
            [FromQuery] DateOnly? journeyDate,
            [FromQuery] int limit = 200)
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);

            var queryable = dbContext.FlightReservations
                .AsNoTracking()
                .Include(x => x.Segments)
                .AsQueryable();

            // Exclude cancelled bookings at DB query level (only active bookings should be fetched)
            queryable = queryable.Where(x => x.CancelledAtUtc == null &&
                                             x.Status != "Cancelled" &&
                                             x.Status != "CancellationPending" &&
                                             x.Status != "PartiallyCancelled" &&
                                             (x.Status == null || !x.Status.Contains("Cancel")));

            if (!string.IsNullOrWhiteSpace(pnr))
            {
                var normalized = pnr.Trim();
                queryable = queryable.Where(x => EF.Functions.Like(x.Pnr, normalized) || EF.Functions.Like(x.BookingReference, normalized));
            }

            if (!string.IsNullOrWhiteSpace(passengerPhone))
            {
                queryable = queryable.Where(x => x.PassengerPhone.Contains(passengerPhone.Trim()));
            }

            if (!string.IsNullOrWhiteSpace(status) && !status.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var s = status.Trim();
                if (s.Equals("Booked", StringComparison.OrdinalIgnoreCase) || s.Equals("Confirmed", StringComparison.OrdinalIgnoreCase) || s.Equals("Success", StringComparison.OrdinalIgnoreCase))
                {
                    queryable = queryable.Where(x => x.Status == "Booked" || x.Status == "Confirmed" || x.Status == "Success" || x.Status == "SUCCESS");
                }
                else if (!s.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
                {
                    queryable = queryable.Where(x => x.Status == s);
                }
            }

            if (journeyDate.HasValue)
            {
                var (startUtc, endUtc) = GetUtcRangeForIstDate(journeyDate.Value);
                queryable = queryable.Where(x => 
                                                 x.DepartureTime >= startUtc &&
                                                 x.DepartureTime < endUtc);
            }

            var bookings = await queryable
                .OrderByDescending(x => x.BookedAtUtc)
                .Take(limit)
                .ToListAsync();

            var bookingIds = bookings.Select(b => b.Id).ToList();

            var payments = await dbContext.Payments
                .AsNoTracking()
                .Where(p => p.BookingType == "Flight" && p.BookingReferenceId != null && bookingIds.Contains(p.BookingReferenceId.Value))
                .ToListAsync();

            var paymentsByBooking = payments
                .GroupBy(p => p.BookingReferenceId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(p => p.CreatedAt).FirstOrDefault());

            var passengers = await dbContext.FlightReservationPassengers
                .AsNoTracking()
                .Where(p => bookingIds.Contains(p.FlightReservationId))
                .ToListAsync();

            var passengersByBooking = passengers
                .GroupBy(p => p.FlightReservationId)
                .ToDictionary(g => g.Key, g => g.ToList());


            var response = bookings.Select(x =>
            {
                var flightSegments = x.Segments?
                    .OrderBy(s => s.TripIndicator)
                    .ThenBy(s => s.SegmentIndicator)
                    .ToList() ?? new List<FlightReservationSegment>();

                string tripType = "OneWay";
                if (flightSegments.Count > 1)
                {
                    bool isRoundTrip = flightSegments.Count == 2 &&
                        flightSegments[0].FromCity.Equals(flightSegments[1].ToCity, StringComparison.OrdinalIgnoreCase) &&
                        flightSegments[0].ToCity.Equals(flightSegments[1].FromCity, StringComparison.OrdinalIgnoreCase);
                    
                    tripType = isRoundTrip ? "RoundTrip" : "MultiCity";
                }

                // Preserve exact segment sequence without Distinct()
                string route = flightSegments.Count > 0
                    ? string.Join(" - ", flightSegments.Select(s => s.FromCity).Concat(new[] { flightSegments.Last().ToCity }))
                    : $"{x.FromCity} - {x.ToCity}";

                var segmentDtos = flightSegments.Select(s => new FlightSegmentDto
                {
                    SegmentIndicator = s.SegmentIndicator,
                    TripIndicator = s.TripIndicator,
                    Airline = string.IsNullOrWhiteSpace(s.Airline) ? x.Airline : s.Airline,
                    FlightNumber = string.IsNullOrWhiteSpace(s.FlightNumber) ? x.FlightNumber : s.FlightNumber,
                    Origin = s.FromCity,
                    Destination = s.ToCity,
                    DepartureTimeIst = ToIst(s.DepartureTime),
                    ArrivalTimeIst = ToIst(s.ArrivalTime),
                    DurationMinutes = s.Duration,
                    Pnr = string.IsNullOrWhiteSpace(s.Pnr) ? x.Pnr : s.Pnr,
                    Baggage = s.Baggage,
                    CabinBaggage = s.CabinBaggage
                }).ToList();

                passengersByBooking.TryGetValue(x.Id, out var paxList);
                var passengerDtos = (paxList ?? new List<FlightReservationPassenger>()).Select(p => new AdminFlightPassengerDto
                {
                    Id = p.Id,
                    FullName = p.FullName,
                    PassengerType = p.PassengerType,
                    Gender = p.Gender,
                    SeatNumber = p.SeatNumber,
                    TicketNumber = p.TicketNumber,
                    Status = p.Status
                }).ToList();



                paymentsByBooking.TryGetValue(x.Id, out var payment);
                var convenienceFee = payment?.ConvenienceFee ?? 0m;
                var customerFare = x.CustomerFareInr > 0 ? x.CustomerFareInr : x.TotalPriceInr;
                decimal resolvedSsrAmount = x.SsrAmountInr > 0m
                    ? x.SsrAmountInr
                    : PickNBook.Api.Helpers.FlightSsrHelper.ExtractSsrAmountFromSrdvJson(x.SrdvTicketResponseJson);
                var profit = PickNBook.Api.Helpers.FlightSsrHelper.CalculateProfit(
                    customerFare, x.NetFareInr, x.TotalPriceInr, resolvedSsrAmount, convenienceFee);

                decimal resolvedBaseFare = x.SupplierBaseFare;
                decimal resolvedTax = x.SupplierTaxAmount;
                if ((resolvedBaseFare == 0m || resolvedTax == 0m) && !string.IsNullOrWhiteSpace(x.SrdvTicketResponseJson) && x.SrdvTicketResponseJson.TrimStart().StartsWith("{"))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(x.SrdvTicketResponseJson);
                        var root = doc.RootElement;
                        var resp = root.TryGetProperty("Response", out var rNode) ? rNode : root;
                        System.Text.Json.JsonElement fareEl = default;
                        if (resp.TryGetProperty("FlightItinerary", out var fi) && fi.TryGetProperty("Fare", out var itinFare))
                            fareEl = itinFare;
                        else if (resp.TryGetProperty("Fare", out var dFare))
                            fareEl = dFare;

                        if (fareEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            if (resolvedBaseFare == 0m && fareEl.TryGetProperty("BaseFare", out var bf) && decimal.TryParse(bf.ToString(), out var bVal))
                                resolvedBaseFare = bVal;
                            if (resolvedTax == 0m && fareEl.TryGetProperty("Tax", out var tx) && decimal.TryParse(tx.ToString(), out var tVal))
                                resolvedTax = tVal;
                        }

                        if (resolvedBaseFare == 0m && resolvedTax == 0m && resp.TryGetProperty("FlightItinerary", out var fi2) &&
                            fi2.TryGetProperty("Passenger", out var ticketPaxList) && ticketPaxList.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            foreach (var pEl in ticketPaxList.EnumerateArray())
                            {
                                if (pEl.TryGetProperty("Fare", out var pFare) && pFare.ValueKind == System.Text.Json.JsonValueKind.Object)
                                {
                                    if (pFare.TryGetProperty("BaseFare", out var pbf) && decimal.TryParse(pbf.ToString(), out var pbVal))
                                        resolvedBaseFare += pbVal;
                                    if (pFare.TryGetProperty("Tax", out var ptx) && decimal.TryParse(ptx.ToString(), out var ptVal))
                                        resolvedTax += ptVal;
                                }
                            }
                        }
                    }
                    catch { }
                }

                return new AdminFlightBookingResponseDto
                {
                    Id = x.Id,
                    BookingReference = x.BookingReference,
                    Pnr = x.Pnr,
                    TripType = tripType,
                    Status = BookingStatusResolver.ResolveStatus(
                        x.Status,
                        payment?.Status,
                        payment?.FulfillmentStatus,
                        x.DepartureTime),

                    BookingDateUtc = DateTime.SpecifyKind(x.BookedAtUtc, DateTimeKind.Utc),
                    BookingDateIst = ToIst(x.BookedAtUtc),
                    JourneyDateIst = DateOnly.FromDateTime(ToIst(x.DepartureTime)),

                    // Backward-compatible frontend fields
                    FromCity = x.FromCity,
                    ToCity = x.ToCity,
                    Segment = $"{x.FromCity} - {x.ToCity}",
                    Passenger = x.PassengerName,
                    PassengerName = x.PassengerName,
                    PassengerPhone = x.PassengerPhone,
                    PassengerEmail = x.PassengerEmail,
                    BookedBy = x.UserId,

                    // Summary & Route
                    Route = route,
                    Airline = x.Airline,
                    FlightNumber = x.FlightNumber,
                    TravelClass = x.TravelClass,

                    // Collections
                    Segments = segmentDtos,
                    Passengers = passengerDtos,

                    // Financial breakdown
                    BaseFareInr = resolvedBaseFare,
                    TaxInr = resolvedTax,
                    MarkupAmountInr = x.MarkupAmount > 0 ? x.MarkupAmount : x.B2CMarkupAmountInr,
                    DiscountAmountInr = x.DiscountAmountInr > 0 ? x.DiscountAmountInr : x.B2CDiscountAmountInr,
                    ConvenienceFeeInr = convenienceFee,
                    SsrAmountInr = resolvedSsrAmount,
                    CustomerFareInr = customerFare,
                    NetFareInr = 0m,
                    ProfitInr = profit,

                    // Source from Payments table
                    PaymentStatus = payment?.Status,
                    RefundStatus = payment?.RefundStatus,
                    FulfillmentStatus = payment?.FulfillmentStatus,

                    // Cancellation details
                    CancelledAtUtc = x.CancelledAtUtc,
                    CancelledAtIst = x.CancelledAtUtc.HasValue ? ToIst(x.CancelledAtUtc.Value) : (DateTime?)null,
                    CancellationReason = x.CancellationReason,
                    CancellationChargeInr = x.CancellationChargeInr,
                    RefundAmountInr = x.RefundAmountInr,

                    // SRDV & Dynamic Cancellation Policy Fields
                    SrdvBookingId = x.SrdvBookingId,
                    ReturnPnr = x.ReturnPnr,
                    GdsPnr = x.GdsPnr,
                    CancellationPolicyJson = x.CancellationPolicyJson,
                    FareRulesJson = x.FareRulesJson,
                    NonRefundable = x.NonRefundable,
                    DepartureTimeIst = ToIst(x.DepartureTime),
                    ArrivalTimeIst = ToIst(x.ArrivalTime)
                };
            })
            .Where(x => !string.Equals(x.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) &&
                        !x.Status.Contains("Cancel", StringComparison.OrdinalIgnoreCase) &&
                        (!string.IsNullOrWhiteSpace(status) && !status.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
                            ? (x.Status.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase) ||
                               (status.Trim().Equals("Booked", StringComparison.OrdinalIgnoreCase) && (x.Status == "Booked" || x.Status == "Confirmed" || x.Status == "SUCCESS")) ||
                               (status.Trim().Equals("Confirmed", StringComparison.OrdinalIgnoreCase) && (x.Status == "Booked" || x.Status == "Confirmed" || x.Status == "SUCCESS")))
                            : true))
            .ToList();

            return Ok(response);
        }

        [HttpGet("discounts")]
        public async Task<IActionResult> GetDiscounts()
        {
            var rows = await dbContext.FlightDiscounts
                .AsNoTracking()
                .OrderByDescending(x => x.UpdateDateUtc)
                .ToListAsync();

            var response = rows.Select(x => new
            {
                x.Id,
                x.Value,
                x.DiscountType,
                x.Name,
                x.UpdateDateUtc,
                x.UpdatedBy,
                x.Remark,
                x.Status
            });

            return Ok(response);
        }

        [HttpPost("discounts")]
        public async Task<IActionResult> CreateDiscount([FromBody] FlightDiscountRequestDto request)
        {
            var error = ValidateFlightDiscountRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var now = DateTime.UtcNow;
            var row = new FlightDiscount
            {
                Value = request.Value,
                DiscountType = NormalizeDiscountType(request.DiscountType),
                Name = request.Name.Trim(),
                EntryDateUtc = now,
                UpdateDateUtc = now,
                UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy),
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim(),
                Status = NormalizeStatus(request.Status)
            };

            dbContext.FlightDiscounts.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetDiscountById), new { id = row.Id }, row);
        }

        [HttpGet("discounts/{id:int}")]
        public async Task<IActionResult> GetDiscountById(int id)
        {
            var row = await dbContext.FlightDiscounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Discount not found.");
            }

            return Ok(row);
        }

        [HttpPut("discounts/{id:int}")]
        public async Task<IActionResult> UpdateDiscount(int id, [FromBody] FlightDiscountRequestDto request)
        {
            var row = await dbContext.FlightDiscounts.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Discount not found.");
            }

            var error = ValidateFlightDiscountRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            row.Value = request.Value;
            row.DiscountType = NormalizeDiscountType(request.DiscountType);
            row.Name = request.Name.Trim();
            row.UpdateDateUtc = DateTime.UtcNow;
            row.UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy);
            row.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
            row.Status = NormalizeStatus(request.Status);

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("discounts/{id:int}")]
        public async Task<IActionResult> DeleteDiscount(int id)
        {
            var row = await dbContext.FlightDiscounts.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Discount not found.");
            }

            dbContext.FlightDiscounts.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Discount deleted." });
        }

        [HttpPost("discounts/{discountId:int}/conditions")]
        public async Task<IActionResult> AddDiscountCondition(int discountId, [FromBody] CreateFlightDiscountConditionDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var discount = await dbContext.FlightDiscounts.FirstOrDefaultAsync(x => x.Id == discountId);
            if (discount == null)
            {
                return NotFound("Discount not found.");
            }

            var condition = new FlightDiscountCondition
            {
                FlightDiscountId = discountId,
                ConditionType = request.ConditionType.Trim(),
                ConditionOperator = request.ConditionOperator.Trim(),
                Value1 = request.Value1.Trim(),
                Value2 = request.Value2?.Trim()
            };

            dbContext.FlightDiscountConditions.Add(condition);
            await dbContext.SaveChangesAsync();

            return Ok(new { message = "Discount condition added successfully.", condition });
        }

        [HttpGet("discounts/{discountId:int}/conditions")]
        public async Task<IActionResult> GetDiscountConditions(int discountId)
        {
            var discount = await dbContext.FlightDiscounts.AnyAsync(x => x.Id == discountId);
            if (!discount)
            {
                return NotFound("Discount not found.");
            }

            var conditions = await dbContext.FlightDiscountConditions
                .Where(x => x.FlightDiscountId == discountId)
                .ToListAsync();

            return Ok(conditions);
        }

        [HttpDelete("discounts/conditions/{conditionId:int}")]
        public async Task<IActionResult> DeleteDiscountCondition(int conditionId)
        {
            var condition = await dbContext.FlightDiscountConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
            if (condition == null)
            {
                return NotFound("Condition not found.");
            }

            dbContext.FlightDiscountConditions.Remove(condition);
            await dbContext.SaveChangesAsync();

            return Ok(new { message = "Condition deleted successfully." });
        }

        [HttpGet("remarks")]
        public async Task<IActionResult> GetRemarks()
        {
            var rows = await dbContext.FlightRemarks
                .AsNoTracking()
                .OrderByDescending(x => x.UpdateDateUtc)
                .ToListAsync();

            return Ok(rows);
        }

        [HttpPost("remarks")]
        public async Task<IActionResult> CreateRemark([FromBody] FlightRemarkRequestDto request)
        {
            var error = ValidateFlightRemarkRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var now = DateTime.UtcNow;
            var row = new FlightRemark
            {
                EntryDateUtc = now,
                UpdateDateUtc = now,
                SourceType = request.SourceType.Trim(),
                UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy),
                Remark = request.Remark.Trim(),
                Status = NormalizeStatus(request.Status)
            };

            dbContext.FlightRemarks.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetRemarkById), new { id = row.Id }, row);
        }

        [HttpGet("remarks/{id:int}")]
        public async Task<IActionResult> GetRemarkById(int id)
        {
            var row = await dbContext.FlightRemarks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Remark not found.");
            }

            return Ok(row);
        }

        [HttpPut("remarks/{id:int}")]
        public async Task<IActionResult> UpdateRemark(int id, [FromBody] FlightRemarkRequestDto request)
        {
            var row = await dbContext.FlightRemarks.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Remark not found.");
            }

            var error = ValidateFlightRemarkRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            row.UpdateDateUtc = DateTime.UtcNow;
            row.SourceType = request.SourceType.Trim();
            row.UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy);
            row.Remark = request.Remark.Trim();
            row.Status = NormalizeStatus(request.Status);

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("remarks/{id:int}")]
        public async Task<IActionResult> DeleteRemark(int id)
        {
            var row = await dbContext.FlightRemarks.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Remark not found.");
            }

            dbContext.FlightRemarks.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Remark deleted." });
        }

        [HttpGet("coupons")]
        public async Task<IActionResult> GetCoupons()
        {
            var rows = await dbContext.FlightCoupons
                .AsNoTracking()
                .OrderByDescending(x => x.EntryDateUtc)
                .ToListAsync();

            var response = rows.Select(x => new
            {
                x.Id,
                x.Value,
                x.CouponType,
                x.CouponCode,
                x.StartDate,
                x.ExpiryDate,
                x.UseLimit,
                x.UsedCount,
                x.Status,
                InsertDateUtc = x.EntryDateUtc,
                x.Remark
            });

            return Ok(response);
        }

        [HttpPost("coupons")]
        public async Task<IActionResult> CreateCoupon([FromBody] FlightCouponRequestDto request)
        {
            var error = ValidateFlightCouponRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var row = new FlightCoupon
            {
                Value = request.Value,
                CouponType = NormalizeDiscountType(request.CouponType),
                CouponCode = request.CouponCode.Trim().ToUpperInvariant(),
                StartDate = request.StartDate,
                ExpiryDate = request.ExpiryDate,
                UseLimit = request.UseLimit,
                UsedCount = 0,
                Status = NormalizeStatus(request.Status),
                EntryDateUtc = DateTime.UtcNow,
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
            };

            dbContext.FlightCoupons.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetCouponById), new { id = row.Id }, row);
        }

        [HttpGet("coupons/{id:int}")]
        public async Task<IActionResult> GetCouponById(int id)
        {
            var row = await dbContext.FlightCoupons.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Coupon not found.");
            }

            return Ok(row);
        }

        [HttpPut("coupons/{id:int}")]
        public async Task<IActionResult> UpdateCoupon(int id, [FromBody] FlightCouponRequestDto request)
        {
            var row = await dbContext.FlightCoupons.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Coupon not found.");
            }

            var error = ValidateFlightCouponRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            row.Value = request.Value;
            row.CouponType = NormalizeDiscountType(request.CouponType);
            row.CouponCode = request.CouponCode.Trim().ToUpperInvariant();
            row.StartDate = request.StartDate;
            row.ExpiryDate = request.ExpiryDate;
            row.UseLimit = request.UseLimit;
            row.Status = NormalizeStatus(request.Status);
            row.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("coupons/{id:int}")]
        public async Task<IActionResult> DeleteCoupon(int id)
        {
            var row = await dbContext.FlightCoupons.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Coupon not found.");
            }

            dbContext.FlightCoupons.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Coupon deleted." });
        }

        [HttpGet("coupons/used")]
        public async Task<IActionResult> GetUsedCoupons([FromQuery] string? couponCode, [FromQuery] int limit = 200)
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);
            var queryable = dbContext.FlightCouponUsages.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                var normalized = couponCode.Trim().ToUpperInvariant();
                queryable = queryable.Where(x => x.CouponCode.ToUpper() == normalized);
            }

            var rows = await queryable
                .OrderByDescending(x => x.UsedAtUtc)
                .Take(limit)
                .ToListAsync();

            var response = rows.Select(x => new
            {
                x.Id,
                BookingId = x.FlightReservationId,
                x.CouponCode,
                UsedDateUtc = x.UsedAtUtc,
                x.TotalFareInr,
                x.CouponType,
                x.CouponValue,
                x.CouponAmountInr,
                x.BookingStatus
            });

            return Ok(response);
        }

        [HttpGet("convenience-fee")]
        public async Task<IActionResult> GetConvenienceFee()
        {
            var row = await dbContext.FlightConvenienceFees
                .AsNoTracking()
                .OrderByDescending(x => x.UpdateDateUtc)
                .FirstOrDefaultAsync();

            if (row is null)
            {
                return Ok(new { message = "No convenience fee configured." });
            }

            return Ok(row);
        }

        [HttpPut("convenience-fee")]
        public async Task<IActionResult> UpdateConvenienceFee([FromBody] FlightConvenienceFeeRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (request.Value < 0)
            {
                return BadRequest("Value must be greater than or equal to 0.");
            }

            if (!AllowedDiscountTypes.Contains(request.AmountType.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return BadRequest($"AmountType must be one of: {string.Join(", ", AllowedDiscountTypes)}.");
            }

            var now = DateTime.UtcNow;
            var row = await dbContext.FlightConvenienceFees.FirstOrDefaultAsync();
            if (row is null)
            {
                row = new FlightConvenienceFee
                {
                    AmountType = NormalizeDiscountType(request.AmountType),
                    Value = request.Value,
                    EntryDateUtc = now,
                    UpdateDateUtc = now,
                    UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy),
                    Status = NormalizeStatus(request.Status)
                };
                dbContext.FlightConvenienceFees.Add(row);
            }
            else
            {
                row.AmountType = NormalizeDiscountType(request.AmountType);
                row.Value = request.Value;
                row.UpdateDateUtc = now;
                row.UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy);
                row.Status = NormalizeStatus(request.Status);
            }

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpGet("cancellations")]
        public async Task<IActionResult> GetCancellations([FromQuery] int limit = 200)
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);
            var rows = await dbContext.FlightCancellationRequests
                .AsNoTracking()
                .Include(x => x.FlightReservation)
                .OrderByDescending(x => x.RequestDateUtc)
                .Take(limit)
                .ToListAsync();

            var bookingReferences = rows
                .Select(x => x.FlightReservation?.BookingReference)
                .Where(r => !string.IsNullOrEmpty(r))
                .Distinct()
                .ToList();

            var bookingCancellations = bookingReferences.Count > 0
                ? await dbContext.BookingCancellations
                    .AsNoTracking()
                    .Where(c => c.BookingType == "Flight" && bookingReferences.Contains(c.BookingReference))
                    .OrderByDescending(c => c.CreatedAtUtc)
                    .ToListAsync()
                : new List<BookingCancellation>();

            var cancellationLookup = bookingCancellations
                .GroupBy(c => c.BookingReference)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var bookingIds = rows
                .Select(x => x.FlightReservation?.Id)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var payments = bookingIds.Count > 0
                ? await dbContext.Payments
                    .AsNoTracking()
                    .Where(p => p.BookingType == "Flight" && p.BookingId.HasValue && bookingIds.Contains(p.BookingId.Value))
                    .OrderByDescending(p => p.CreatedAt)
                    .ToListAsync()
                : new List<Payment>();

            var paymentLookup = payments
                .Where(p => p.BookingId.HasValue)
                .GroupBy(p => p.BookingId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            var response = rows
                .Where(x => x.FlightReservation != null)
                .Select(x =>
                {
                    var booking = x.FlightReservation!;

                    cancellationLookup.TryGetValue(booking.BookingReference, out var cancellation);
                    paymentLookup.TryGetValue(booking.Id, out var payment);

                    // Prefer active refund status from cancellation or payment
                    var rawRefundStatus = !string.IsNullOrWhiteSpace(cancellation?.RefundStatus) && !cancellation.RefundStatus.Equals("NOT_REQUIRED", StringComparison.OrdinalIgnoreCase)
                        ? cancellation.RefundStatus
                        : (!string.IsNullOrWhiteSpace(payment?.RefundStatus) && !payment.RefundStatus.Equals("NotRequired", StringComparison.OrdinalIgnoreCase)
                            ? payment.RefundStatus
                            : (cancellation?.RefundStatus ?? x.CustomerRefundStatus));

                    var resolvedRefundStatus = CancellationStatusMapper.ResolveRefundStatus(
                        rawRefundStatus,
                        cancellation?.Status ?? x.CancellationStatus,
                        x.CustomerRefundAmountInr);

                    var adminRefundStatus = !string.IsNullOrWhiteSpace(x.AdminRefundStatus)
                        ? x.AdminRefundStatus
                        : "Pending";


                    decimal totalFare = booking.CustomerFareInr > 0 ? booking.CustomerFareInr : booking.TotalPriceInr;
                    decimal resolvedSsr = booking.SsrAmountInr > 0m
                        ? booking.SsrAmountInr
                        : PickNBook.Api.Helpers.FlightSsrHelper.ExtractSsrAmountFromSrdvJson(booking.SrdvTicketResponseJson);
                    decimal offeredFare = booking.NetFareInr > 0
                        ? booking.NetFareInr + resolvedSsr
                        : (booking.SupplierTotalFare > 0 ? booking.SupplierTotalFare + resolvedSsr : totalFare);

                    // Airlines cancellation charges: prefer actual supplier cancellation charge from cancellation record
                    decimal airlineCancellationCharges = cancellation != null && cancellation.SupplierCancellationCharge > 0
                        ? cancellation.SupplierCancellationCharge
                        : x.AdminCancellationChargeInr;

                    // Service charge
                    decimal adminServiceCharge = cancellation != null ? 0m : x.AdminServiceChargeInr;
                    decimal totalCancellationAndService = airlineCancellationCharges + adminServiceCharge;

                    // admin refund amount = offered fare - airlines cancellation charges
                    decimal adminRefund = (airlineCancellationCharges > 0 || cancellation != null)
                        ? Math.Max(0m, offeredFare - airlineCancellationCharges)
                        : (x.AdminRefundAmountInr > 0 ? x.AdminRefundAmountInr : 0m);

                    decimal customerRefund = x.CustomerRefundAmountInr;

                    // calculatedProfit = (offered fare - (Cancellation charges all including service charge )) - Customer Refund
                    decimal profit;
                    if (airlineCancellationCharges > 0 || customerRefund > 0 || adminRefund > 0 || x.CustomerCancellationChargeInr > 0)
                    {
                        decimal customerRetained = Math.Max(0m, totalFare - customerRefund);
                        decimal supplierRetained = Math.Max(0m, offeredFare - adminRefund);
                        profit = Math.Round(customerRetained - supplierRetained, 2);
                    }
                    else
                    {
                        profit = totalFare - offeredFare;
                    }

                    // Cancellation status is "Pending" for active cancellation requests awaiting fulfillment / on-hold refund
                    var rawStatus = !string.IsNullOrWhiteSpace(x.CancellationStatus) && !x.CancellationStatus.Equals("Pending", StringComparison.OrdinalIgnoreCase)
                        ? x.CancellationStatus
                        : (!string.IsNullOrWhiteSpace(cancellation?.Status) && !cancellation.Status.Equals("Pending", StringComparison.OrdinalIgnoreCase)
                            ? cancellation.Status
                            : (!string.IsNullOrWhiteSpace(booking.Status) ? booking.Status : (x.CancellationStatus ?? "Pending")));

                    var displayCancellationStatus = string.IsNullOrWhiteSpace(rawStatus) ? "Pending" : rawStatus.Trim();




                    return new AdminFlightCancellationRequestDto
                    {
                        Id = x.Id,
                        BookingId = booking.Id,
                        BookingReference = booking.BookingReference,
                        Pnr = booking.Pnr,
                        RequestDateUtc = DateTime.SpecifyKind(x.RequestDateUtc, DateTimeKind.Utc),
                        Segment = $"{booking.FromCity} - {booking.ToCity}",
                        Customer = booking.PassengerName,
                        CustomerPhone = booking.PassengerPhone,
                        CustomerEmail = booking.PassengerEmail,
                        Status = displayCancellationStatus,
                        CustomerRefundStatus = resolvedRefundStatus,
                        AdminRefundStatus = adminRefundStatus,
                        TotalPriceInr = totalFare,
                        TotalFare = totalFare,
                        Fare = totalFare,
                        NetFareInr = offeredFare,
                        Profit = profit,
                        CalculatedProfit = profit,
                        CustomerRefundAmountInr = customerRefund,
                        AdminRefundAmountInr = adminRefund,
                        CustomerCancellationChargeInr = x.CustomerCancellationChargeInr,
                        CustomerServiceChargeInr = x.CustomerServiceChargeInr,
                        AdminServiceChargeInr = adminServiceCharge,
                        Remark = x.AdminRemark,
                        CancellationPolicyJson = booking.CancellationPolicyJson,
                        FareRulesJson = booking.FareRulesJson,
                        NonRefundable = booking.NonRefundable,
                        DepartureTimeUtc = booking.DepartureTime,
                        JourneyDate = booking.DepartureTime.ToString("yyyy-MM-dd"),
                        JourneyDateIst = IndiaTimeHelper.FormatIst(booking.DepartureTime, "yyyy-MM-dd"),
                        ProviderName = booking.Airline,
                        TravelClass = booking.TravelClass,
                        Details = new AdminFlightCancellationDetailsDto
                        {
                            CancellationStatus = displayCancellationStatus,
                            CustomerRefundStatus = resolvedRefundStatus,
                            AdminRefundStatus = adminRefundStatus,
                            TotalFare = totalFare,
                            NetFare = offeredFare,
                            CalculatedProfit = profit,
                            CustomerRefundAmountInr = customerRefund,
                            CustomerCancellationChargeInr = x.CustomerCancellationChargeInr,
                            CustomerServiceChargeInr = x.CustomerServiceChargeInr,
                            AdminRefundAmountInr = adminRefund,
                            AdminServiceChargeInr = adminServiceCharge,
                            SupplierRemark = x.SupplierRemark,
                            CustomerRemark = x.CustomerRemark,
                            AdminRemark = x.AdminRemark
                        }
                    };
                })
                .ToList();

            return Ok(response);
        }

        [HttpPost("cancellations")]
        public async Task<IActionResult> CreateCancellation([FromBody] FlightCancellationRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var booking = await dbContext.FlightReservations.FirstOrDefaultAsync(x => x.Id == request.FlightReservationId);
            if (booking is null)
            {
                return BadRequest("FlightReservationId is invalid.");
            }

            var row = new FlightCancellationRequest
            {
                FlightReservationId = request.FlightReservationId,
                RequestDateUtc = DateTime.UtcNow,
                CancellationStatus = NormalizeStatus(request.CancellationStatus),
                CustomerRefundStatus = NormalizeStatus(request.CustomerRefundStatus),
                AdminRefundStatus = NormalizeStatus(request.AdminRefundStatus),
                CustomerRefundAmountInr = request.CustomerRefundAmountInr,
                CustomerCancellationChargeInr = request.CustomerCancellationChargeInr,
                CustomerServiceChargeInr = request.CustomerServiceChargeInr,
                AdminRefundAmountInr = request.AdminRefundAmountInr,
                AdminCancellationChargeInr = request.AdminCancellationChargeInr,
                AdminServiceChargeInr = request.AdminServiceChargeInr,
                SupplierRemark = request.SupplierRemark,
                CustomerRemark = request.CustomerRemark,
                AdminRemark = request.AdminRemark
            };

            dbContext.FlightCancellationRequests.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetCancellationById), new { id = row.Id }, row);
        }

        [HttpGet("cancellations/{id:int}")]
        public async Task<IActionResult> GetCancellationById(int id)
        {
            var row = await dbContext.FlightCancellationRequests.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Cancellation not found.");
            }

            return Ok(row);
        }

        [HttpPut("cancellations/{id:int}")]
        public async Task<IActionResult> UpdateCancellation(int id, [FromBody] FlightCancellationRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var row = await dbContext.FlightCancellationRequests.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Cancellation not found.");
            }

            if (request.CustomerRefundAmountInr < 0 ||
                request.CustomerCancellationChargeInr < 0 ||
                request.CustomerServiceChargeInr < 0 ||
                request.AdminRefundAmountInr < 0 ||
                request.AdminCancellationChargeInr < 0 ||
                request.AdminServiceChargeInr < 0)
            {
                return BadRequest("Refund amounts and fee charges cannot be negative.");
            }

            row.CancellationStatus = NormalizeStatus(request.CancellationStatus);
            row.CustomerRefundStatus = NormalizeStatus(request.CustomerRefundStatus);
            row.AdminRefundStatus = NormalizeStatus(request.AdminRefundStatus);
            row.CustomerRefundAmountInr = request.CustomerRefundAmountInr;
            row.CustomerCancellationChargeInr = request.CustomerCancellationChargeInr;
            row.CustomerServiceChargeInr = request.CustomerServiceChargeInr;
            row.AdminRefundAmountInr = request.AdminRefundAmountInr;
            row.AdminCancellationChargeInr = request.AdminCancellationChargeInr;
            row.AdminServiceChargeInr = request.AdminServiceChargeInr;
            row.SupplierRemark = request.SupplierRemark;
            row.CustomerRemark = request.CustomerRemark;
            row.AdminRemark = request.AdminRemark;

            // When admin approves and marks cancellation status "Completed", "Approved", "Success", or "Cancelled", route refund
            if (string.Equals(row.CancellationStatus, "Completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.CancellationStatus, "Approved", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.CancellationStatus, "Success", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.CancellationStatus, "Cancelled", StringComparison.OrdinalIgnoreCase))
            {
                var reservation = await dbContext.FlightReservations.FirstOrDefaultAsync(r => r.Id == row.FlightReservationId);
                if (reservation != null)
                {
                    reservation.Status = row.IsPartialCancellation ? "Partially Cancelled" : "Cancelled";
                    reservation.CancelledAtUtc ??= DateTime.UtcNow;
                    reservation.CancellationChargeInr = row.CustomerCancellationChargeInr;
                    reservation.RefundAmountInr = row.CustomerRefundAmountInr;
                    reservation.CancellationReason = row.CustomerRemark ?? row.AdminRemark;

                    if (row.CustomerRefundAmountInr > 0 &&
                        !string.Equals(row.CustomerRefundStatus, "Refunded", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(reservation.UserId, out int uId))
                    {
                        var payment = await dbContext.Payments.FirstOrDefaultAsync(p => (p.UserId == reservation.UserId || p.CustomerPhone == reservation.PassengerPhone) && (p.BookingReferenceId == reservation.Id || p.BookingId == reservation.Id || p.PaymentReference == reservation.BookingReference) && p.BookingType == "Flight");
                        var routeRes = await refundRouter.RouteAsync(new PickNBook.Api.Services.Interfaces.RefundRouteContext
                        {
                            UserId = uId,
                            BookingType = "Flight",
                            BookingReference = reservation.BookingReference,
                            RefundAmount = row.CustomerRefundAmountInr,
                            PaymentMethod = payment?.PaymentMethod ?? reservation.PaymentMethod ?? "Cashfree",
                            CashfreeOrderId = payment?.CashfreeOrderId,
                            RefundPreference = row.RefundPreference,
                            Reason = row.CustomerRemark ?? row.AdminRemark,
                            TotalPaidAmount = payment?.TotalAmount ?? payment?.FinalPayableAmount ?? reservation.TotalPriceInr,
                            WalletPaidAmount = payment?.WalletUsedAmount ?? reservation.WalletPaidAmount,
                            GatewayPaidAmount = payment?.GatewayPaidAmount ?? reservation.GatewayPaidAmount
                        });

                        row.WalletRefundAmount = routeRes.WalletRefunded;
                        row.GatewayRefundAmount = routeRes.GatewayRefunded;
                        row.CustomerRefundStatus = routeRes.RefundStatus == "COMPLETED" ? "Refunded" : "Processing";
                    }

                    var bookingCancellation = await dbContext.BookingCancellations
                        .FirstOrDefaultAsync(c => c.BookingType == "Flight" && (c.BookingReference == reservation.BookingReference || c.SrdvChangeRequestId == row.SrdvChangeRequestId));
                    if (bookingCancellation != null)
                    {
                        bookingCancellation.Status = "Completed";
                        bookingCancellation.CustomerRefundAmount = row.CustomerRefundAmountInr;
                        bookingCancellation.SupplierCancellationCharge = row.AdminCancellationChargeInr;
                        bookingCancellation.RefundStatus = row.CustomerRefundStatus;
                        bookingCancellation.CompletedAtUtc = DateTime.UtcNow;
                    }

                    // Dispatch Dynamic Cancellation Email & PDF Advice
                    try
                    {
                        var ticketEmailService = HttpContext.RequestServices.GetService<PickNBook.Api.Services.ITicketEmailService>();
                        if (ticketEmailService != null && !string.IsNullOrWhiteSpace(reservation.PassengerEmail))
                        {
                            var cancelEmailReq = new PickNBook.Api.Models.DTOs.SendFlightTicketEmailRequest
                            {
                                ToEmail = reservation.PassengerEmail,
                                PassengerName = reservation.PassengerName,
                                BookingReference = reservation.BookingReference,
                                Airline = reservation.Airline,
                                Origin = reservation.FromCity,
                                Destination = reservation.ToCity,
                                DepartureTime = reservation.DepartureTime,
                                ArrivalTime = reservation.ArrivalTime,
                                BookedAtUtc = reservation.BookedAtUtc,
                                CancelledAtUtc = reservation.CancelledAtUtc ?? DateTime.UtcNow,
                                Pnr = reservation.Pnr,
                                Price = reservation.TotalPriceInr,
                                Currency = "INR",
                                NonRefundable = reservation.NonRefundable,
                                CancellationCharges = reservation.CancellationCharges,
                                IsPartialCancellation = row.IsPartialCancellation
                            };
                            await ticketEmailService.SendFlightCancellationAsync(cancelEmailReq, row.CustomerRefundAmountInr);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to send cancellation email for flight booking {Ref}", reservation.BookingReference);
                    }
                }
            }

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("cancellations/{id:int}")]
        public async Task<IActionResult> DeleteCancellation(int id)
        {
            var row = await dbContext.FlightCancellationRequests.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Cancellation not found.");
            }

            dbContext.FlightCancellationRequests.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Cancellation deleted." });
        }

        [HttpGet("amendments")]
        public async Task<IActionResult> GetAmendments([FromQuery] int limit = 200)
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);
            var rows = await dbContext.FlightAmendmentRequests
                .AsNoTracking()
                .Include(x => x.FlightReservation)
                .OrderByDescending(x => x.RequestDateUtc)
                .Take(limit)
                .ToListAsync();

            var response = rows
                .Where(x => true)
                .Select(x =>
                {
                    var booking = x.FlightReservation!;
                    var flight = booking;
                    return new
                    {
                        x.Id,
                        RequestDateUtc = DateTime.SpecifyKind(x.RequestDateUtc, DateTimeKind.Utc),
                        Segment = $"{flight.FromCity} - {flight.ToCity}",
                        Customer = booking.PassengerName,
                        Status = x.AmendmentStatus,
                        Remark = x.AdminRemark,
                        Details = new
                        {
                            x.AmendmentStatus,
                            x.SupplierRemark,
                            x.CustomerRemark,
                            x.AdminRemark
                        }
                    };
                })
                .ToList();

            return Ok(response);
        }

        [HttpPost("amendments")]
        public async Task<IActionResult> CreateAmendment([FromBody] FlightAmendmentRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var booking = await dbContext.FlightReservations.FirstOrDefaultAsync(x => x.Id == request.FlightReservationId);
            if (booking is null)
            {
                return BadRequest("FlightReservationId is invalid.");
            }

            var row = new FlightAmendmentRequest
            {
                FlightReservationId = request.FlightReservationId,
                RequestDateUtc = DateTime.UtcNow,
                AmendmentStatus = NormalizeStatus(request.AmendmentStatus),
                SupplierRemark = request.SupplierRemark,
                CustomerRemark = request.CustomerRemark,
                AdminRemark = request.AdminRemark
            };

            dbContext.FlightAmendmentRequests.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetAmendmentById), new { id = row.Id }, row);
        }

        [HttpGet("amendments/{id:int}")]
        public async Task<IActionResult> GetAmendmentById(int id)
        {
            var row = await dbContext.FlightAmendmentRequests.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Amendment not found.");
            }

            return Ok(row);
        }

        [HttpPut("amendments/{id:int}")]
        public async Task<IActionResult> UpdateAmendment(int id, [FromBody] FlightAmendmentRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var row = await dbContext.FlightAmendmentRequests.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Amendment not found.");
            }

            row.AmendmentStatus = NormalizeStatus(request.AmendmentStatus);
            row.SupplierRemark = request.SupplierRemark;
            row.CustomerRemark = request.CustomerRemark;
            row.AdminRemark = request.AdminRemark;

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("amendments/{id:int}")]
        public async Task<IActionResult> DeleteAmendment(int id)
        {
            var row = await dbContext.FlightAmendmentRequests.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Amendment not found.");
            }

            dbContext.FlightAmendmentRequests.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Amendment deleted." });
        }

        [HttpGet("searches")]
        public async Task<IActionResult> GetSearchHistory([FromQuery] int limit = 200)
        {
            return Ok(new List<object>());
        }

        [HttpGet("pending-airlines")]
        public async Task<IActionResult> GetPendingAirlines()
        {
            var rows = await dbContext.PendingAirlines
                .AsNoTracking()
                .OrderByDescending(x => x.UpdatedOnUtc)
                .ToListAsync();

            return Ok(rows);
        }

        [HttpPost("pending-airlines")]
        public async Task<IActionResult> CreatePendingAirline([FromBody] PendingAirlineRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (string.IsNullOrWhiteSpace(request.AirlineCode) || string.IsNullOrWhiteSpace(request.FareType))
            {
                return BadRequest("AirlineCode and FareType are required.");
            }

            var row = new PendingAirline
            {
                AirlineCode = request.AirlineCode.Trim().ToUpperInvariant(),
                FareType = request.FareType.Trim(),
                UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy),
                UpdatedOnUtc = DateTime.UtcNow,
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
            };

            dbContext.PendingAirlines.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetPendingAirlineById), new { id = row.Id }, row);
        }

        [HttpGet("pending-airlines/{id:int}")]
        public async Task<IActionResult> GetPendingAirlineById(int id)
        {
            var row = await dbContext.PendingAirlines.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Pending airline not found.");
            }

            return Ok(row);
        }

        [HttpPut("pending-airlines/{id:int}")]
        public async Task<IActionResult> UpdatePendingAirline(int id, [FromBody] PendingAirlineRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (string.IsNullOrWhiteSpace(request.AirlineCode) || string.IsNullOrWhiteSpace(request.FareType))
            {
                return BadRequest("AirlineCode and FareType are required.");
            }

            var row = await dbContext.PendingAirlines.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Pending airline not found.");
            }

            row.AirlineCode = request.AirlineCode.Trim().ToUpperInvariant();
            row.FareType = request.FareType.Trim();
            row.UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy);
            row.UpdatedOnUtc = DateTime.UtcNow;
            row.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("pending-airlines/{id:int}")]
        public async Task<IActionResult> DeletePendingAirline(int id)
        {
            var row = await dbContext.PendingAirlines.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Pending airline not found.");
            }

            dbContext.PendingAirlines.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Pending airline deleted." });
        }

        [HttpGet("airlines")]
        public async Task<IActionResult> GetAirlines()
        {
            var rows = await dbContext.Airlines.AsNoTracking().OrderBy(x => x.Name).ToListAsync();
            return Ok(rows);
        }

        [HttpPost("airlines")]
        public async Task<IActionResult> CreateAirline([FromBody] AirlineRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Code))
            {
                return BadRequest("Name and Code are required.");
            }

            var row = new Airline
            {
                Name = request.Name.Trim(),
                Code = request.Code.Trim().ToUpperInvariant(),
                ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim(),
                Status = NormalizeStatus(request.Status)
            };

            dbContext.Airlines.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetAirlineById), new { id = row.Id }, row);
        }

        [HttpGet("airlines/{id:int}")]
        public async Task<IActionResult> GetAirlineById(int id)
        {
            var row = await dbContext.Airlines.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Airline not found.");
            }

            return Ok(row);
        }

        [HttpPut("airlines/{id:int}")]
        public async Task<IActionResult> UpdateAirline(int id, [FromBody] AirlineRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            var row = await dbContext.Airlines.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Airline not found.");
            }

            row.Name = request.Name.Trim();
            row.Code = request.Code.Trim().ToUpperInvariant();
            row.ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim();
            row.Status = NormalizeStatus(request.Status);

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("airlines/{id:int}")]
        public async Task<IActionResult> DeleteAirline(int id)
        {
            var row = await dbContext.Airlines.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Airline not found.");
            }

            dbContext.Airlines.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Airline deleted." });
        }

        [HttpGet("airline-webcheck")]
        public async Task<IActionResult> GetAirlineWebcheckLinks()
        {
            var rows = await dbContext.AirlineWebcheckLinks.AsNoTracking().OrderBy(x => x.Airline).ToListAsync();
            return Ok(rows);
        }

        [HttpPost("airline-webcheck")]
        public async Task<IActionResult> CreateAirlineWebcheckLink([FromBody] AirlineWebcheckLinkRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Airline) ||
                string.IsNullOrWhiteSpace(request.AirlineCode) ||
                string.IsNullOrWhiteSpace(request.Url))
            {
                return BadRequest("Airline, AirlineCode and Url are required.");
            }

            if (request.Airline.Length > 120)
            {
                return BadRequest("Airline name cannot exceed 120 characters.");
            }

            if (request.AirlineCode.Length > 10)
            {
                return BadRequest("AirlineCode cannot exceed 10 characters.");
            }

            if (request.Url.Length > 500)
            {
                return BadRequest("Url cannot exceed 500 characters.");
            }

            var trimmedUrl = request.Url.Trim();
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uriResult) ||
                (uriResult.Scheme != Uri.UriSchemeHttp && uriResult.Scheme != Uri.UriSchemeHttps))
            {
                return BadRequest("Url must be a valid HTTP or HTTPS URL.");
            }

            var normalizedCode = request.AirlineCode.Trim().ToUpperInvariant();
            var exists = await dbContext.AirlineWebcheckLinks.AnyAsync(x => x.AirlineCode == normalizedCode);
            if (exists)
            {
                return BadRequest($"Webcheck link for airline code '{normalizedCode}' already exists.");
            }

            var row = new AirlineWebcheckLink
            {
                Airline = request.Airline.Trim(),
                AirlineCode = normalizedCode,
                Url = trimmedUrl
            };

            dbContext.AirlineWebcheckLinks.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetAirlineWebcheckLinkById), new { id = row.Id }, row);
        }

        [HttpGet("airline-webcheck/{id:int}")]
        public async Task<IActionResult> GetAirlineWebcheckLinkById(int id)
        {
            var row = await dbContext.AirlineWebcheckLinks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Webcheck link not found.");
            }

            return Ok(row);
        }

        [HttpPut("airline-webcheck/{id:int}")]
        public async Task<IActionResult> UpdateAirlineWebcheckLink(int id, [FromBody] AirlineWebcheckLinkRequestDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
            }

            if (string.IsNullOrWhiteSpace(request.Airline) ||
                string.IsNullOrWhiteSpace(request.AirlineCode) ||
                string.IsNullOrWhiteSpace(request.Url))
            {
                return BadRequest("Airline, AirlineCode and Url are required.");
            }

            if (request.Airline.Length > 120)
            {
                return BadRequest("Airline name cannot exceed 120 characters.");
            }

            if (request.AirlineCode.Length > 10)
            {
                return BadRequest("AirlineCode cannot exceed 10 characters.");
            }

            if (request.Url.Length > 500)
            {
                return BadRequest("Url cannot exceed 500 characters.");
            }

            var trimmedUrl = request.Url.Trim();
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uriResult) ||
                (uriResult.Scheme != Uri.UriSchemeHttp && uriResult.Scheme != Uri.UriSchemeHttps))
            {
                return BadRequest("Url must be a valid HTTP or HTTPS URL.");
            }

            var normalizedCode = request.AirlineCode.Trim().ToUpperInvariant();
            var exists = await dbContext.AirlineWebcheckLinks.AnyAsync(x => x.AirlineCode == normalizedCode && x.Id != id);
            if (exists)
            {
                return BadRequest($"Webcheck link for airline code '{normalizedCode}' already exists.");
            }

            var row = await dbContext.AirlineWebcheckLinks.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Webcheck link not found.");
            }

            row.Airline = request.Airline.Trim();
            row.AirlineCode = normalizedCode;
            row.Url = trimmedUrl;

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("airline-webcheck/{id:int}")]
        public async Task<IActionResult> DeleteAirlineWebcheckLink(int id)
        {
            var row = await dbContext.AirlineWebcheckLinks.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Webcheck link not found.");
            }

            dbContext.AirlineWebcheckLinks.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Webcheck link deleted." });
        }

        [HttpGet("popular-destinations")]
        [HttpGet("popular-routes")]
        public async Task<IActionResult> GetPopularDestinations()
        {
            var rows = await dbContext.PopularDestinations
                .AsNoTracking()
                .OrderByDescending(x => x.EntryDateUtc)
                .ToListAsync();

            return Ok(rows);
        }

        [HttpPost("popular-destinations")]
        [HttpPost("popular-routes")]
        public async Task<IActionResult> CreatePopularDestination([FromBody] PopularDestinationRequestDto request)
        {
            var error = ValidatePopularDestinationRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var row = new PopularDestination
            {
                EntryDateUtc = DateTime.UtcNow,
                Title = request.Title.Trim(),
                SubTitle = request.SubTitle.Trim(),
                ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim(),
                Category = request.Category.Trim(),
                Placement = string.IsNullOrWhiteSpace(request.Placement) ? "Main" : request.Placement.Trim(),
                Url = string.IsNullOrWhiteSpace(request.Url) ? null : request.Url.Trim(),
                Status = NormalizeStatus(request.Status)
            };

            dbContext.PopularDestinations.Add(row);
            await dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetPopularDestinationById), new { id = row.Id }, row);
        }

        [HttpGet("popular-destinations/{id:int}")]
        [HttpGet("popular-routes/{id:int}")]
        public async Task<IActionResult> GetPopularDestinationById(int id)
        {
            var row = await dbContext.PopularDestinations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Popular destination not found.");
            }

            return Ok(row);
        }

        [HttpPut("popular-destinations/{id:int}")]
        [HttpPut("popular-routes/{id:int}")]
        public async Task<IActionResult> UpdatePopularDestination(int id, [FromBody] PopularDestinationRequestDto request)
        {
            var error = ValidatePopularDestinationRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var row = await dbContext.PopularDestinations.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Popular destination not found.");
            }

            row.Title = request.Title.Trim();
            row.SubTitle = request.SubTitle.Trim();
            row.ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim();
            row.Category = request.Category.Trim();
            row.Placement = string.IsNullOrWhiteSpace(request.Placement) ? "Main" : request.Placement.Trim();
            row.Url = string.IsNullOrWhiteSpace(request.Url) ? null : request.Url.Trim();
            row.Status = NormalizeStatus(request.Status);

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpDelete("popular-destinations/{id:int}")]
        [HttpDelete("popular-routes/{id:int}")]
        public async Task<IActionResult> DeletePopularDestination(int id)
        {
            var row = await dbContext.PopularDestinations.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Popular destination not found.");
            }

            dbContext.PopularDestinations.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Popular destination deleted." });
        }

        private static string? ValidatePopularDestinationRequest(PopularDestinationRequestDto request)
        {
            if (request is null)
            {
                return "Request body is required.";
            }

            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return "Title is required.";
            }

            if (string.IsNullOrWhiteSpace(request.Category))
            {
                return "Category is required.";
            }

            if (string.IsNullOrWhiteSpace(request.SubTitle))
            {
                return "SubTitle is required.";
            }

            if (request.Title.Length > 120)
            {
                return "Title cannot exceed 120 characters.";
            }

            if (request.SubTitle.Length > 180)
            {
                return "SubTitle cannot exceed 180 characters.";
            }

            if (request.ImageUrl is not null && request.ImageUrl.Length > 500)
            {
                return "ImageUrl cannot exceed 500 characters.";
            }

            if (request.Category.Length > 80)
            {
                return "Category cannot exceed 80 characters.";
            }

            if (request.Placement is not null && request.Placement.Length > 20)
            {
                return "Placement cannot exceed 20 characters.";
            }

            if (request.Url is not null && request.Url.Length > 500)
            {
                return "Url cannot exceed 500 characters.";
            }

            if (request.Status is not null && request.Status.Length > 20)
            {
                return "Status cannot exceed 20 characters.";
            }

            return null;
        }

        private static string? ValidateFlightDiscountRequest(FlightDiscountRequestDto request)
        {
            if (request is null)
            {
                return "Request body is required.";
            }

            if (request.Value <= 0)
            {
                return "Value must be greater than 0.";
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return "Name is required.";
            }

            if (string.IsNullOrWhiteSpace(request.DiscountType))
            {
                return "DiscountType is required.";
            }

            if (!AllowedDiscountTypes.Contains(request.DiscountType.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return $"DiscountType must be one of: {string.Join(", ", AllowedDiscountTypes)}.";
            }

            return null;
        }

        private static string? ValidateFlightRemarkRequest(FlightRemarkRequestDto request)
        {
            if (request is null)
            {
                return "Request body is required.";
            }

            if (string.IsNullOrWhiteSpace(request.SourceType))
            {
                return "SourceType is required.";
            }

            if (string.IsNullOrWhiteSpace(request.Remark))
            {
                return "Remark is required.";
            }

            return null;
        }

        private static string? ValidateFlightCouponRequest(FlightCouponRequestDto request)
        {
            if (request is null)
            {
                return "Request body is required.";
            }

            if (request.Value <= 0)
            {
                return "Value must be greater than 0.";
            }

            if (string.IsNullOrWhiteSpace(request.CouponType))
            {
                return "CouponType is required.";
            }

            if (!AllowedDiscountTypes.Contains(request.CouponType.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return $"CouponType must be one of: {string.Join(", ", AllowedDiscountTypes)}.";
            }

            if (string.IsNullOrWhiteSpace(request.CouponCode))
            {
                return "CouponCode is required.";
            }

            if (request.ExpiryDate < request.StartDate)
            {
                return "ExpiryDate must be on or after StartDate.";
            }

            if (request.UseLimit < 0)
            {
                return "UseLimit must be greater than or equal to 0.";
            }

            return null;
        }

        private static string NormalizeDiscountType(string value)
        {
            var normalized = value.Trim();
            return AllowedDiscountTypes.First(x => x.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeStatus(string? status)
        {
            return string.IsNullOrWhiteSpace(status) ? "Active" : status.Trim();
        }

        private static string NormalizeUpdatedBy(string? updatedBy)
        {
            return string.IsNullOrWhiteSpace(updatedBy) ? "system" : updatedBy.Trim();
        }

        private static (DateTime StartUtc, DateTime EndUtc) GetUtcRangeForIstDate(DateOnly date)
        {
            var startIst = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, IndiaOffset);
            var endIst = startIst.AddDays(1);
            return (startIst.UtcDateTime, endIst.UtcDateTime);
        }

        private static DateTime ToIst(DateTime utcDateTime)
        {
            return DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc).Add(IndiaOffset);
        }

        [HttpPost("ApiBalanceCheck")]
        public async Task<IActionResult> ApiBalanceCheck([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ApiBalanceRequestDto? request = null)
        {
            try
            {
                request ??= new ApiBalanceRequestDto();
                if (string.IsNullOrWhiteSpace(request.EndUserIp) || request.EndUserIp == "127.0.0.1")
                {
                    request.EndUserIp = HttpContext.GetClientIpAddress();
                }

                var res = await srdvFlightService.GetApiBalanceCheckAsync(request);

                if (res.Error != null && res.Error.ErrorCode == 6000)
                {
                    return StatusCode(StatusCodes.Status401Unauthorized, new
                    {
                        message = "SRDV master account does not exist or Api-Token is invalid.",
                        error = res.Error
                    });
                }

                if (res.Error != null && res.Error.ErrorCode != 0)
                {
                    return StatusCode(StatusCodes.Status502BadGateway, new
                    {
                        message = "Failed to fetch SRDV Flight API balance check from upstream supplier.",
                        error = res.Error
                    });
                }

                return Ok(res);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error getting API balance check.");
                return StatusCode(500, new { message = "Failed to retrieve API balance check.", error = ex.Message });
            }
        }

        [HttpPost("ApiBalanceLog")]
        public async Task<IActionResult> ApiBalanceLog([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ApiBalanceRequestDto? request = null)
        {
            try
            {
                request ??= new ApiBalanceRequestDto();
                if (string.IsNullOrWhiteSpace(request.EndUserIp) || request.EndUserIp == "127.0.0.1")
                {
                    request.EndUserIp = HttpContext.GetClientIpAddress();
                }

                var res = await srdvFlightService.GetApiBalanceLogAsync(request);

                if (res.Error != null && res.Error.ErrorCode == 6000)
                {
                    return StatusCode(StatusCodes.Status401Unauthorized, new
                    {
                        message = "SRDV master account does not exist or Api-Token is invalid.",
                        error = res.Error
                    });
                }

                if (res.Error != null && res.Error.ErrorCode != 0)
                {
                    return StatusCode(StatusCodes.Status502BadGateway, new
                    {
                        message = "Failed to fetch SRDV Flight API balance log from upstream supplier.",
                        error = res.Error
                    });
                }

                return Ok(res);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error getting API balance log.");
                return StatusCode(500, new { message = "Failed to retrieve API balance log.", error = ex.Message });
            }
        }

        [HttpGet("bookings/{id}/voucher")]
        public async Task<IActionResult> DownloadVoucher(string id)
        {
            int? parsedId = int.TryParse(id, out int bid) ? bid : null;
            var booking = await dbContext.FlightReservations
                .AsNoTracking()
                .FirstOrDefaultAsync(x => (parsedId.HasValue && x.Id == parsedId.Value || x.BookingReference == id || x.Pnr == id));

            if (booking == null)
            {
                return NotFound(new { message = "Flight booking not found." });
            }

            try
            {
                global::User? agentInfo = null;
                if (int.TryParse(booking.UserId, out var aId) && aId > 0)
                {
                    agentInfo = await dbContext.Users.FindAsync(aId);
                }

                var passengers = await dbContext.FlightReservationPassengers
                    .AsNoTracking()
                    .Where(p => p.FlightReservationId == booking.Id)
                    .Select(p => new FlightPassengerTicketDto
                    {
                        FullName = p.FullName,
                        PassengerType = p.PassengerType,
                        Gender = p.Gender,
                        SeatNumber = p.SeatNumber,
                        TicketNumber = p.TicketNumber
                    }).ToListAsync();

                var segments = await dbContext.FlightReservationSegments
                    .AsNoTracking()
                    .Where(s => s.FlightReservationId == booking.Id)
                    .Select(s => new FlightTicketSegmentDto
                    {
                        Airline = s.Airline,
                        FlightNumber = s.FlightNumber,
                        FromCity = s.FromCity,
                        ToCity = s.ToCity,
                        DepartureTime = s.DepartureTime,
                        ArrivalTime = s.ArrivalTime,
                        Pnr = s.Pnr,
                        Status = s.Status
                    }).ToListAsync();

                var emailReq = new SendFlightTicketEmailRequest
                {
                    ToEmail = string.IsNullOrEmpty(booking.PassengerEmail) ? (agentInfo?.Email ?? "") : booking.PassengerEmail,
                    PassengerName = booking.PassengerName,
                    BookingReference = booking.BookingReference,
                    Airline = booking.Airline,
                    Origin = booking.FromCity,
                    Destination = booking.ToCity,
                    DepartureTime = booking.DepartureTime,
                    ArrivalTime = booking.ArrivalTime,
                    BookedAtUtc = booking.BookedAtUtc,
                    CancelledAtUtc = booking.CancelledAtUtc,
                    Pnr = booking.Pnr,
                    Price = booking.TotalPriceInr,
                    Currency = "INR",
                    NonRefundable = booking.NonRefundable,
                    CancellationCharges = booking.CancellationCharges,
                    PartialSegmentCancellation = booking.PartialSegmentCancellation,
                    AgentCompanyName = agentInfo?.CompanyName,
                    AgentLogoUrl = agentInfo?.AgentLogoUrl,
                    Passengers = passengers,
                    Segments = segments
                };

                var pdfService = ticketPdfService ?? HttpContext.RequestServices.GetRequiredService<PickNBook.Api.Services.ITicketPdfService>();
                bool isCancelledVoucher = !string.IsNullOrWhiteSpace(booking.Status) && booking.Status.Contains("Cancel", StringComparison.OrdinalIgnoreCase);
                var pdfs = pdfService.GenerateFlightTicketPdf(emailReq, isCancelled: isCancelledVoucher, refundAmount: booking.RefundAmountInr ?? 0m);

                if (pdfs == null || pdfs.Count == 0)
                {
                    return StatusCode(500, new { message = "Failed to generate flight ticket PDF." });
                }

                if (pdfs.Count == 1)
                {
                    return File(pdfs[0].Content, "application/pdf", $"flight-voucher-{booking.BookingReference}.pdf");
                }

                using var outDoc = new PdfSharpCore.Pdf.PdfDocument();
                foreach (var (_, content) in pdfs)
                {
                    using var inStream = new MemoryStream(content);
                    using var inDoc = PdfSharpCore.Pdf.IO.PdfReader.Open(inStream, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import);
                    for (int i = 0; i < inDoc.PageCount; i++)
                    {
                        outDoc.AddPage(inDoc.Pages[i]);
                    }
                }
                using var outStream = new MemoryStream();
                outDoc.Save(outStream, false);
                return File(outStream.ToArray(), "application/pdf", $"flight-voucher-{booking.BookingReference}.pdf");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to generate flight ticket PDF for booking {Id}", booking.Id);
                return StatusCode(500, new { message = "Failed to generate voucher PDF: " + ex.Message });
            }
        }
    }

}
