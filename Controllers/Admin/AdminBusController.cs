using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.DTOs;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using PickNBook.Api.Extensions;

using PickNBook.Api.Helpers;
using PickNBook.Api.Services;
using PickNBook.Api.Models.Entities;

namespace PickNBook.Api.Controllers
{
    [ApiController]
    [Route("api/admin/bus")]
    public class AdminBusController(
        AppDbContext dbContext, 
        PickNBook.Api.Services.ISrdvBusService srdvBusService, 
        IMemoryCache cache,
        PickNBook.Api.Services.Notifications.Interfaces.INotificationService notificationService,
        ITicketEmailService ticketEmailService,
        ITicketPdfService ticketPdfService) : AdminApiController
    {
        private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
        private static readonly string[] AllowedDiscountTypes = ["Percentage", "Fixed"];
        private static readonly string[] AllowedMarkupTypes = ["Percentage", "Fixed"];
        private static readonly string[] AllowedGstCategories = ["AC", "Non-AC","VOLVO"];

      

        [HttpGet("bookings")]
        public async Task<IActionResult> GetBookingList(
            [FromQuery] string? status,
            [FromQuery] string? pnr,
            [FromQuery] DateOnly? journeyDate,
            [FromQuery] int limit = 200) 
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);

            var sql = "SELECT * FROM v_BusBookingSummary WHERE 1=1";
            var parameters = new Dapper.DynamicParameters();

            if (!string.IsNullOrWhiteSpace(status))
            {
                var s = status.Trim();
                if (!s.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    if (s.Equals("Booked", StringComparison.OrdinalIgnoreCase) || s.Equals("Success", StringComparison.OrdinalIgnoreCase) || s.Equals("Confirmed", StringComparison.OrdinalIgnoreCase))
                    {
                        sql += " AND Status IN ('Booked', 'SUCCESS', 'Confirmed', 'Success')";
                    }
                    else
                    {
                        sql += " AND Status = @Status";
                        parameters.Add("Status", s);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(pnr))
            {
                sql += " AND (Pnr LIKE @Pnr OR BookingReference LIKE @Pnr)";
                parameters.Add("Pnr", pnr.Trim());
            }

            if (journeyDate.HasValue)
            {
                var startDate = journeyDate.Value.ToDateTime(TimeOnly.MinValue);
                var endDate = startDate.AddDays(1);
                sql += " AND DepartureTime >= @StartDate AND DepartureTime < @EndDate";
                parameters.Add("StartDate", startDate);
                parameters.Add("EndDate", endDate);
            }

            sql += " ORDER BY BookedAtUtc DESC LIMIT @Limit";
            parameters.Add("Limit", limit);

            using var connection = dbContext.Database.GetDbConnection();
            var bookingSummaries = await connection.QueryAsync<BusBookingSummary>(sql, parameters);
            var bookingIds = bookingSummaries.Select(b => b.Id).ToList();

            var reservations = await dbContext.BusReservations
                .AsNoTracking()
                .Where(r => bookingIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id);

            var payments = await dbContext.Payments
                .AsNoTracking()
                .Where(p => p.BookingType == "Bus" && p.BookingReferenceId != null && bookingIds.Contains(p.BookingReferenceId.Value))
                .ToListAsync();

            var paymentsByBooking = payments
                .GroupBy(p => p.BookingReferenceId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(p => p.CreatedAt).FirstOrDefault());

            var response = bookingSummaries.Select(x =>
            {
                var departIst = x.DepartureTime;
                var arriveIst = x.ArrivalTime;
                var journeyDateIst = DateOnly.FromDateTime(departIst);

                reservations.TryGetValue(x.Id, out var res);
                paymentsByBooking.TryGetValue(x.Id, out var payment);

                var resolvedStatus = BookingStatusResolver.ResolveStatus(
                    x.Status, 
                    payment?.Status, 
                    payment?.FulfillmentStatus, 
                    x.DepartureTime);

                return new
                {
                    x.Id,
                    BookingDateUtc = DateTime.SpecifyKind(x.BookedAtUtc, DateTimeKind.Utc),
                    BookingDateIst = ToIst(x.BookedAtUtc),
                    Pax = x.SeatsBooked,
                    PassengerName = res?.PassengerName ?? string.Empty,
                    PassengerPhone = res?.PassengerPhone ?? string.Empty,
                    PassengerEmail = res?.PassengerEmail,
                    x.Segment,
                    JourneyDateIst = journeyDateIst,
                    DepartureTimeIst = departIst,
                    ArrivalTimeIst = arriveIst,
                    x.Pnr,
                    x.BookingReference,
                    Status = resolvedStatus,
                    PaymentStatus = payment?.Status,
                    RefundStatus = payment?.RefundStatus,
                    FulfillmentStatus = payment?.FulfillmentStatus,
                    x.BusOperator,
                    x.BusType,
                    x.CustomerFareInr,
                    x.NetFareInr,
                    x.ProfitInr,
                    x.DiscountAmountInr,
                    x.ConvenienceFeeInr,
                    x.BaseFareInr,
                    x.MarkupAmountInr,
                    x.TaxableFareInr
                };
            })
            .Where(x => !string.IsNullOrWhiteSpace(status)
                ? x.Status.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase)
                : x.Status == "Booked")
            .ToList();

            return Ok(response);
        }

        [HttpPost("bookings/{bookingId:int}/cancel")]
        public async Task<IActionResult> CancelBooking(int bookingId, [FromBody] AdminCancelBusBookingRequestDto request)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            var reservation = await dbContext.BusReservations
                .Include(r => r.BusBooking)
                .FirstOrDefaultAsync(r => r.Id == bookingId);

            if (reservation == null || reservation.BusBooking == null)
            {
                return NotFound(new { message = "Booking not found." });
            }

            if (reservation.Status == "Cancelled")
            {
                return BadRequest(new { message = "Booking is already cancelled." });
            }

            var passengers = await dbContext.BusReservationPassengers
                .Where(p => p.BusReservationId == bookingId)
                .ToListAsync();

            bool providerCancelled = false;
            string providerMessage = string.Empty;

            bool partialAllowed = false;
            string actualTraceId = reservation.BusBooking.TraceId ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(reservation.SrdvBookingResponseJson))
            {
                try
                {
                    var j = System.Text.Json.JsonDocument.Parse(reservation.SrdvBookingResponseJson);
                    if (j.RootElement.TryGetProperty("TraceId", out var traceProp) && traceProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var traceStr = traceProp.GetString();
                        if (!string.IsNullOrWhiteSpace(traceStr))
                        {
                            actualTraceId = traceStr;
                        }
                    }
                    if (j.RootElement.TryGetProperty("PartialCancellationAllowed", out var pc))
                    {
                        partialAllowed = pc.ValueKind == System.Text.Json.JsonValueKind.String 
                            ? pc.GetString()?.ToLower() == "true" 
                            : pc.GetBoolean();
                    }
                }
                catch { }
            }

            List<BusReservationPassenger> activePassengers = [];
            decimal thisRefund = 0m;

            try
            {
                activePassengers = passengers.Where(p => !p.IsCancelled).ToList();
                int initialActiveCount = activePassengers.Count;

                if (request.PassengerIdsToCancel != null && request.PassengerIdsToCancel.Any())
                {
                    var passengersToCancel = activePassengers.Where(p => request.PassengerIdsToCancel.Contains(p.Id)).ToList();
                    
                    if (passengersToCancel.Count < activePassengers.Count && !partialAllowed)
                    {
                        return BadRequest(new { message = "Provider does not allow partial cancellations." });
                    }

                    activePassengers = passengersToCancel;
                }

                if (!activePassengers.Any())
                {
                    return BadRequest(new { message = "No valid active passengers selected for cancellation." });
                }

                var seatNumbers = activePassengers
                    .Where(x => !string.IsNullOrWhiteSpace(x.SeatNumber))
                    .Select(x => x.SeatNumber!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (seatNumbers.Any())
                {
                    if (!long.TryParse(actualTraceId, out var parsedTraceId) || parsedTraceId <= 0)
                    {
                        throw new Exception("Invalid TraceId on booking.");
                    }

                    var adminRemarks = string.IsNullOrWhiteSpace(request.Reason) ? "Cancelled by admin" : request.Reason.Trim();
                    var v9Result = await srdvBusService.CancelTicketV9Async(
                        parsedTraceId,
                        seatNumbers,
                        adminRemarks
                    );

                    if (!v9Result.Success)
                    {
                        if (v9Result.IsExplicitSupplierRejection)
                        {
                            throw new Exception($"SRDV Provider Error: {v9Result.ErrorMessage}");
                        }
                        else
                        {
                            // Ambiguous outcome: check BookingDetails
                            var details = await srdvBusService.GetBookingDetailsAsync(actualTraceId);
                            var isConfirmed = details?.Result?.Cancellations != null && details.Result.Cancellations.Any(c =>
                                (string.Equals(c.Status, "Success", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(c.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(c.Status, "Completed", StringComparison.OrdinalIgnoreCase)) &&
                                c.SeatName != null && new HashSet<string>(c.SeatName, StringComparer.OrdinalIgnoreCase).SetEquals(seatNumbers));

                            if (!isConfirmed)
                            {
                                throw new Exception($"SRDV Cancel timed out or ambiguous. Please verify booking status manually. Error: {v9Result.ErrorMessage}");
                            }
                        }
                    }
                }

                foreach (var p in activePassengers)
                {
                    p.IsCancelled = true;
                    p.CancelledAtUtc = DateTime.UtcNow;
                }
                providerCancelled = true;

                // Calculate refund proportionally including margin and rounding
                decimal proportionalCustomerPaid = (reservation.CustomerFareInr / Math.Max(1, passengers.Count)) * activePassengers.Count;
                decimal proportionalSupplierDebit = (reservation.NetFareInr > 0 ? reservation.NetFareInr : reservation.TotalPriceInr) / Math.Max(1, passengers.Count) * activePassengers.Count;
                decimal marginDiff = Math.Max(0m, proportionalCustomerPaid - proportionalSupplierDebit);
                decimal rawRefund = Math.Max(0m, proportionalSupplierDebit - request.CancellationCharges) + marginDiff;
                thisRefund = Math.Round(rawRefund, 0, MidpointRounding.AwayFromZero);
                if (thisRefund > proportionalCustomerPaid) thisRefund = proportionalCustomerPaid;
                
                reservation.CancellationChargeInr = (reservation.CancellationChargeInr ?? 0m) + request.CancellationCharges;
                reservation.RefundAmountInr = (reservation.RefundAmountInr ?? 0m) + thisRefund;
            }
            catch (Exception ex)
            {
                providerMessage = ex.Message;
            }

            var allCancelled = passengers.All(p => p.IsCancelled);
            reservation.Status = allCancelled ? "Cancelled" : "Partially Cancelled";
            if (allCancelled)
            {
                reservation.CancelledAtUtc = DateTime.UtcNow;
            }

            // Sync Payment and BookingCancellation lifecycle
            var payment = await dbContext.Payments.FirstOrDefaultAsync(p => p.BookingType == "Bus" && p.BookingId == bookingId);
            if (payment != null)
            {
                var busRefund = reservation.RefundAmountInr ?? 0m;
                payment.RefundStatus = busRefund > 0 ? "Pending" : "NotRequired";
                payment.RefundReason = string.IsNullOrWhiteSpace(request.Reason) ? "Cancelled by admin" : request.Reason.Trim();
                payment.UpdatedAt = DateTime.UtcNow;

                var existingCancel = await dbContext.BookingCancellations.FirstOrDefaultAsync(c => c.PaymentId == payment.Id);
                if (existingCancel == null)
                {
                    var newCancel = new PickNBook.Api.Models.Entities.BookingCancellation
                    {
                        BookingReference = reservation.BookingReference,
                        BookingType = "Bus",
                        PaymentId = payment.Id,
                        UserId = reservation.UserId,
                        OriginalCustomerPaid = payment.FinalPayableAmount,
                        SupplierAmount = reservation.NetFareInr > 0 ? reservation.NetFareInr : reservation.TotalPriceInr,
                        SupplierCancellationCharge = reservation.CancellationChargeInr ?? 0m,
                        SupplierRefundAmount = Math.Max(0m, (reservation.NetFareInr > 0 ? reservation.NetFareInr : reservation.TotalPriceInr) - (reservation.CancellationChargeInr ?? 0m)),
                        CustomerRefundAmount = busRefund,
                        SrdvStatus = providerCancelled ? "Success" : "Failed",
                        Status = busRefund > 0 ? "Pending" : "Completed",
                        RefundStatus = busRefund > 0 ? "PENDING" : "NOT_REQUIRED",
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    dbContext.BookingCancellations.Add(newCancel);
                }
                else
                {
                    existingCancel.SupplierCancellationCharge = reservation.CancellationChargeInr ?? 0m;
                    existingCancel.CustomerRefundAmount = busRefund;
                    existingCancel.SrdvStatus = providerCancelled ? "Success" : "Failed";
                    existingCancel.RefundStatus = busRefund > 0 ? "PENDING" : "NOT_REQUIRED";
                }
            }

            await dbContext.SaveChangesAsync();

            if (!string.IsNullOrWhiteSpace(reservation.PassengerEmail))
            {
                try
                {
                    var newlyCancelledSeatNumbers = string.Join(", ", activePassengers
                        .Select(x => x.SeatNumber)
                        .Where(x => !string.IsNullOrWhiteSpace(x)));

                    await ticketEmailService.SendBusCancellationAsync(
                        new SendBusTicketEmailRequest
                        {
                            ToEmail = reservation.PassengerEmail,
                            PassengerName = reservation.PassengerName,
                            BookingReference = reservation.BookingReference,
                            Pnr = reservation.Pnr,
                            TicketNo = reservation.SrdvTicketNo,
                            OperatorName = reservation.BusBooking.OperatorName,
                            BusType = reservation.BusBooking.BusType,
                            Origin = srdvBusService.MapCityCodeToName(reservation.BusBooking.FromCity),
                            Destination = srdvBusService.MapCityCodeToName(reservation.BusBooking.ToCity),
                            DepartureTime = reservation.BusBooking.DepartureTime,
                            ArrivalTime = reservation.BusBooking.ArrivalTime,
                            BoardingPointTime = reservation.BoardingPointTime ?? reservation.BusBooking.DepartureTime,
                            ArrivalPointTime = reservation.DroppingPointTime ?? reservation.BusBooking.ArrivalTime,
                            IsOvernightArrival = reservation.BusBooking.ArrivalTime.Date > reservation.BusBooking.DepartureTime.Date,
                            DurationMinutes = (int)(reservation.BusBooking.ArrivalTime - reservation.BusBooking.DepartureTime).TotalMinutes,
                            BoardingPoint = !string.IsNullOrWhiteSpace(reservation.BoardingPointName) ? reservation.BoardingPointName : reservation.BusBooking.BoardingPoint,
                            ArrivalPoint = !string.IsNullOrWhiteSpace(reservation.DroppingPointName) ? reservation.DroppingPointName : (!string.IsNullOrWhiteSpace(reservation.BusBooking.DroppingPoint) ? reservation.BusBooking.DroppingPoint : reservation.BusBooking.ToCity),
                            BookedAtUtc = reservation.BookedAtUtc,
                            CancelledAtUtc = reservation.CancelledAtUtc ?? DateTime.UtcNow,

                            // Fare breakdown
                            Price = reservation.TotalPriceInr,
                            BaseFare = reservation.BaseFareInr,
                            Currency = "INR",
                            TotalFareBeforeDiscount = reservation.TotalPriceInr + reservation.DiscountAmountInr,
                            CancellationPoliciesJson = reservation.BusBooking?.CancellationPoliciesJson ?? reservation.CancellationPolicyJson,
                            NetFare = reservation.NetFareInr,
                            GstPercent = reservation.GstPercent,
                            GstAmount = reservation.GstAmountInr,
                            AppliedPromotionCode = reservation.AppliedPromotionCode,
                            AppliedPromotionType = reservation.AppliedPromotionType,
                            DiscountSource = reservation.DiscountSource,
                            DiscountAmount = reservation.DiscountAmountInr > 0 ? reservation.DiscountAmountInr : null,
                            SeatNumber = !string.IsNullOrWhiteSpace(newlyCancelledSeatNumbers) ? newlyCancelledSeatNumbers : "N/A",
                            AutoDiscountAmount = reservation.AutoDiscountAmountInr,
                            CouponDiscountAmount = reservation.CouponDiscountAmountInr,

                            Passengers = activePassengers.Select(p => new BusPassengerSeatDto
                            {
                                FullName = p.FullName,
                                Gender = p.Gender,
                                SeatNumber = p.SeatNumber ?? string.Empty
                            }).ToList()
                        },
                        thisRefund
                    );
                }
                catch
                {
                    // Best-effort dispatch
                }
            }

            return Ok(new
            {
                BookingId = reservation.Id,
                Pnr = reservation.Pnr,
                Status = reservation.Status,
                CancelledAt = reservation.CancelledAtUtc,
                CancellationCharges = reservation.CancellationChargeInr,
                RefundAmount = reservation.RefundAmountInr,
                Message = providerCancelled 
                    ? "Cancellation successful." 
                    : $"Cancellation logged locally. Provider API error: {providerMessage}"
            });
        }


        // GET all markup settings
        [HttpGet("markup-settings")]
        public async Task<IActionResult> GetMarkupSettings()
        {
            var rows = await dbContext.BusMarkupSettings
                .AsNoTracking()
                .OrderByDescending(x => x.UpdateDateUtc)
                .ToListAsync();
            return Ok(rows);
        }

        // GET markup by id
        [HttpGet("markup-settings/{id:int}")]
        public async Task<IActionResult> GetMarkupSettingById(int id)
        {
            var row = await dbContext.BusMarkupSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id);
            if (row == null) return NotFound("Markup setting not found.");
            return Ok(row);
        }

        // POST create markup
        [HttpPost("markup-settings")]
        public async Task<IActionResult> CreateMarkupSetting([FromBody] BusMarkupRequestDto request)
        {
            var error = ValidateMarkupRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var status = string.IsNullOrWhiteSpace(request.Status) ? "Active" : request.Status.Trim();
            var seatType = request.SeatType.Trim();

            if (status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                var existingActive = await dbContext.BusMarkupSettings
                    .Where(x => x.SeatType == seatType && x.Status == "Active")
                    .ToListAsync();

                foreach (var item in existingActive)
                {
                    item.Status = "Inactive";
                    item.UpdateDateUtc = DateTime.UtcNow;
                }
            }

            var now = DateTime.UtcNow;
            var row = new BusMarkupSetting
            {
                SeatType = seatType,
                Value = request.Value,
                MarkupType = request.MarkupType.Trim(),
                Status = status,
                EntryDateUtc = now,
                UpdateDateUtc = now,
                UpdatedBy = request.UpdatedBy.Trim(),
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
            };
            dbContext.BusMarkupSettings.Add(row);
            await dbContext.SaveChangesAsync();
            
            cache.Remove($"BusMarkup_{seatType.ToUpper()}");
            
            return CreatedAtAction(nameof(GetMarkupSettingById), new { id = row.Id }, row);
        }

        // PUT update markup
        [HttpPut("markup-settings/{id:int}")]
        public async Task<IActionResult> UpdateMarkupSetting(int id, [FromBody] BusMarkupRequestDto request)
        {
            var row = await dbContext.BusMarkupSettings.FirstOrDefaultAsync(x => x.Id == id);
            if (row == null) return NotFound("Markup setting not found.");

            var error = ValidateMarkupRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var status = string.IsNullOrWhiteSpace(request.Status) ? "Active" : request.Status.Trim();
            var seatType = request.SeatType.Trim();

            if (status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                var existingActive = await dbContext.BusMarkupSettings
                    .Where(x => x.SeatType == seatType && x.Status == "Active" && x.Id != id)
                    .ToListAsync();

                foreach (var item in existingActive)
                {
                    item.Status = "Inactive";
                    item.UpdateDateUtc = DateTime.UtcNow;
                }
            }

            row.SeatType = seatType;
            row.Value = request.Value;
            row.MarkupType = request.MarkupType.Trim();
            row.Status = status;
            row.UpdateDateUtc = DateTime.UtcNow;
            row.UpdatedBy = request.UpdatedBy.Trim();
            row.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
            await dbContext.SaveChangesAsync();
            
            cache.Remove($"BusMarkup_{seatType.ToUpper()}");
            
            return Ok(row);
        }

        // DELETE markup
        [HttpDelete("markup-settings/{id:int}")]
        public async Task<IActionResult> DeleteMarkupSetting(int id)
        {
            var row = await dbContext.BusMarkupSettings.FindAsync(id);
            if (row == null) return NotFound("Markup setting not found.");
            dbContext.BusMarkupSettings.Remove(row);
            await dbContext.SaveChangesAsync();
            
            cache.Remove($"BusMarkup_{row.SeatType.ToUpper()}");
            
            return Ok(new { message = "Markup setting deleted." });
        }

        // GET all GST settings
        [HttpGet("gst-settings")]
        public async Task<IActionResult> GetGstSettings()
        {
            var rows = await dbContext.BusGstSettings
                .AsNoTracking()
                .OrderByDescending(x => x.UpdateDateUtc)
                .ToListAsync();
            return Ok(rows);
        }

        // GET GST by id
        [HttpGet("gst-settings/{id:int}")]
        public async Task<IActionResult> GetGstSettingById(int id)
        {
            var row = await dbContext.BusGstSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id);
            if (row == null) return NotFound("GST setting not found.");
            return Ok(row);
        }

        // POST create GST
        [HttpPost("gst-settings")]
        public async Task<IActionResult> CreateGstSetting([FromBody] BusGstRequestDto request)
        {
            var error = ValidateGstRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var status = string.IsNullOrWhiteSpace(request.Status) ? "Active" : request.Status.Trim();
            var category = request.GstCategory.Trim();

            if (status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                var existingActive = await dbContext.BusGstSettings
                    .Where(x => x.GstCategory == category && x.Status == "Active")
                    .ToListAsync();

                foreach (var item in existingActive)
                {
                    item.Status = "Inactive";
                    item.UpdateDateUtc = DateTime.UtcNow;
                }
            }

            var now = DateTime.UtcNow;
            var row = new BusGstSetting
            {
                GstCategory = category,
                GstPercent = request.GstPercent,
                Status = status,
                EntryDateUtc = now,
                UpdateDateUtc = now,
                UpdatedBy = request.UpdatedBy.Trim(),
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
            };
            dbContext.BusGstSettings.Add(row);
            await dbContext.SaveChangesAsync();
            return CreatedAtAction(nameof(GetGstSettingById), new { id = row.Id }, row);
        }

        // PUT update GST
        [HttpPut("gst-settings/{id:int}")]
        public async Task<IActionResult> UpdateGstSetting(int id, [FromBody] BusGstRequestDto request)
        {
            var row = await dbContext.BusGstSettings.FirstOrDefaultAsync(x => x.Id == id);
            if (row == null) return NotFound("GST setting not found.");

            var error = ValidateGstRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var status = string.IsNullOrWhiteSpace(request.Status) ? "Active" : request.Status.Trim();
            var category = request.GstCategory.Trim();

            if (status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                var existingActive = await dbContext.BusGstSettings
                    .Where(x => x.GstCategory == category && x.Status == "Active" && x.Id != id)
                    .ToListAsync();

                foreach (var item in existingActive)
                {
                    item.Status = "Inactive";
                    item.UpdateDateUtc = DateTime.UtcNow;
                }
            }

            row.GstCategory = category;
            row.GstPercent = request.GstPercent;
            row.Status = status;
            row.UpdateDateUtc = DateTime.UtcNow;
            row.UpdatedBy = request.UpdatedBy.Trim();
            row.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        // DELETE GST
        [HttpDelete("gst-settings/{id:int}")]
        public async Task<IActionResult> DeleteGstSetting(int id)
        {
            var row = await dbContext.BusGstSettings.FindAsync(id);
            if (row == null) return NotFound("GST setting not found.");
            dbContext.BusGstSettings.Remove(row);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "GST setting deleted." });
        }

        [HttpGet("coupons")]
        public async Task<IActionResult> GetCoupons([FromQuery] string? type = "bus", [FromQuery] string? category = null)
        {
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelQuery = dbContext.HotelCoupons.AsNoTracking().Include(x => x.Conditions).AsQueryable();
                if (!string.IsNullOrWhiteSpace(category))
                {
                    hotelQuery = hotelQuery.Where(x => x.PromotionCategory == category);
                }

                var hotelCoupons = await hotelQuery
                    .OrderByDescending(x => x.EntryDateUtc)
                    .ToListAsync();

                var response = hotelCoupons.Select(x => new
                {
                    x.Id,
                    Type = "hotel",
                    x.PromotionCategory,
                    Title = string.IsNullOrWhiteSpace(x.Title) ? x.CouponCode : x.Title,
                    Description = string.IsNullOrWhiteSpace(x.Description) ? x.Remark : x.Description,
                    x.Value,
                    x.CouponType,
                    x.CouponCode,
                    x.MaxDiscountAmount,
                    x.StartDate,
                    x.ExpiryDate,
                    x.UseLimit,
                    x.UsedCount,
                    x.Status,
                    x.EntryDateUtc,
                    x.MaxUsagePerUser,
                    x.MinBookingAmount,
                    x.IsFirstTimeUserOnly,
                    x.Remark,
                    x.ImageUrl,
                    x.Priority,
                    x.IsAutoApply,
                    x.IsExclusive,
                    Conditions = x.Conditions.Select(c => new
                    {
                        c.Id,
                        c.ConditionType,
                        c.ConditionOperator,
                        c.Value1,
                        c.Value2
                    })
                });

                return Ok(response);
            }

            if (serviceType == "flight")
            {
                var flightQuery = dbContext.FlightCoupons.AsNoTracking().Include(x => x.Conditions).AsQueryable();
                if (!string.IsNullOrWhiteSpace(category))
                {
                    flightQuery = flightQuery.Where(x => x.PromotionCategory == category);
                }

                var flightCoupons = await flightQuery
                    .OrderByDescending(x => x.EntryDateUtc)
                    .ToListAsync();

                var response = flightCoupons.Select(x => new
                {
                    x.Id,
                    Type = "flight",
                    x.PromotionCategory,
                    Title = string.IsNullOrWhiteSpace(x.Title) ? x.CouponCode : x.Title,
                    Description = string.IsNullOrWhiteSpace(x.Description) ? x.Remark : x.Description,
                    x.Value,
                    x.CouponType,
                    x.CouponCode,
                    MaxDiscountAmount = x.MaxDiscountAmount,
                    x.StartDate,
                    x.ExpiryDate,
                    x.UseLimit,
                    x.UsedCount,
                    x.Status,
                    x.EntryDateUtc,
                    MaxUsagePerUser = x.MaxUsagePerUser,
                    MinBookingAmount = x.MinBookingAmount,
                    x.IsFirstTimeUserOnly,
                    x.Remark,
                    x.ImageUrl,
                    x.Priority,
                    x.IsAutoApply,
                    x.IsExclusive,
                    Conditions = x.Conditions.Select(c => new
                    {
                        c.Id,
                        c.ConditionType,
                        c.ConditionOperator,
                        c.Value1,
                        c.Value2
                    })
                });

                return Ok(response);
            }

            // Default: Bus coupons
            var query = dbContext.BusCoupons.AsNoTracking().Include(x => x.Conditions).AsQueryable();
            if (!string.IsNullOrWhiteSpace(category))
            {
                query = query.Where(x => x.PromotionCategory == category);
            }

            var coupons = await query
                .OrderByDescending(x => x.EntryDateUtc)
                .ToListAsync();

            var busResponse = coupons.Select(x => new
            {
                x.Id,
                Type = "bus",
                x.PromotionCategory,
                x.Title,
                x.Description,
                x.Value,
                x.CouponType,
                x.CouponCode,
                x.MaxDiscountAmount,
                x.StartDate,
                x.ExpiryDate,
                x.UseLimit,
                x.UsedCount,
                x.Status,
                x.EntryDateUtc,
                x.MaxUsagePerUser,
                x.MinBookingAmount,
                x.IsFirstTimeUserOnly,
                x.Remark,
                x.ImageUrl,
                x.Priority,
                x.IsAutoApply,
                x.IsExclusive,
                Conditions = x.Conditions.Select(c => new
                {
                    c.Id,
                    c.ConditionType,
                    c.ConditionOperator,
                    c.Value1,
                    c.Value2
                })
            });

            return Ok(busResponse);
        }

        [HttpGet("coupons/{id:int}")]
        public async Task<IActionResult> GetCouponById(int id, [FromQuery] string? type = "bus")
        {
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCoupon = await dbContext.HotelCoupons
                    .Include(c => c.Conditions)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == id);

                if (hotelCoupon is null) return NotFound("Hotel coupon not found.");

                return Ok(new
                {
                    hotelCoupon.Id,
                    Type = "hotel",
                    hotelCoupon.PromotionCategory,
                    Title = string.IsNullOrWhiteSpace(hotelCoupon.Title) ? hotelCoupon.CouponCode : hotelCoupon.Title,
                    Description = string.IsNullOrWhiteSpace(hotelCoupon.Description) ? hotelCoupon.Remark : hotelCoupon.Description,
                    hotelCoupon.Value,
                    hotelCoupon.CouponType,
                    hotelCoupon.CouponCode,
                    hotelCoupon.MaxDiscountAmount,
                    hotelCoupon.StartDate,
                    hotelCoupon.ExpiryDate,
                    hotelCoupon.UseLimit,
                    hotelCoupon.UsedCount,
                    hotelCoupon.Status,
                    hotelCoupon.EntryDateUtc,
                    hotelCoupon.MaxUsagePerUser,
                    hotelCoupon.MinBookingAmount,
                    hotelCoupon.IsFirstTimeUserOnly,
                    hotelCoupon.Remark,
                    hotelCoupon.ImageUrl,
                    hotelCoupon.Priority,
                    hotelCoupon.IsAutoApply,
                    hotelCoupon.IsExclusive,
                    Conditions = hotelCoupon.Conditions.Select(c => new
                    {
                        c.Id,
                        c.ConditionType,
                        c.ConditionOperator,
                        c.Value1,
                        c.Value2
                    })
                });
            }

            if (serviceType == "flight")
            {
                var flightCoupon = await dbContext.FlightCoupons
                    .Include(c => c.Conditions)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == id);

                if (flightCoupon is null) return NotFound("Flight coupon not found.");

                return Ok(new
                {
                    flightCoupon.Id,
                    Type = "flight",
                    flightCoupon.PromotionCategory,
                    Title = string.IsNullOrWhiteSpace(flightCoupon.Title) ? flightCoupon.CouponCode : flightCoupon.Title,
                    Description = string.IsNullOrWhiteSpace(flightCoupon.Description) ? flightCoupon.Remark : flightCoupon.Description,
                    flightCoupon.Value,
                    flightCoupon.CouponType,
                    flightCoupon.CouponCode,
                    MaxDiscountAmount = flightCoupon.MaxDiscountAmount,
                    flightCoupon.StartDate,
                    flightCoupon.ExpiryDate,
                    flightCoupon.UseLimit,
                    flightCoupon.UsedCount,
                    flightCoupon.Status,
                    flightCoupon.EntryDateUtc,
                    MaxUsagePerUser = flightCoupon.MaxUsagePerUser,
                    MinBookingAmount = flightCoupon.MinBookingAmount,
                    flightCoupon.IsFirstTimeUserOnly,
                    flightCoupon.Remark,
                    flightCoupon.ImageUrl,
                    flightCoupon.Priority,
                    flightCoupon.IsAutoApply,
                    flightCoupon.IsExclusive,
                    Conditions = flightCoupon.Conditions.Select(c => new
                    {
                        c.Id,
                        c.ConditionType,
                        c.ConditionOperator,
                        c.Value1,
                        c.Value2
                    })
                });
            }

            var busCoupon = await dbContext.BusCoupons
                .Include(c => c.Conditions)
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id);

            if (busCoupon is null)
            {
                return NotFound("Coupon not found.");
            }

            return Ok(new
            {
                busCoupon.Id,
                Type = "bus",
                busCoupon.PromotionCategory,
                busCoupon.Title,
                busCoupon.Description,
                busCoupon.Value,
                busCoupon.CouponType,
                busCoupon.CouponCode,
                busCoupon.MaxDiscountAmount,
                busCoupon.StartDate,
                busCoupon.ExpiryDate,
                busCoupon.UseLimit,
                busCoupon.UsedCount,
                busCoupon.Status,
                busCoupon.EntryDateUtc,
                busCoupon.MaxUsagePerUser,
                busCoupon.MinBookingAmount,
                busCoupon.IsFirstTimeUserOnly,
                busCoupon.Remark,
                busCoupon.ImageUrl,
                busCoupon.Priority,
                busCoupon.IsAutoApply,
                busCoupon.IsExclusive,
                Conditions = busCoupon.Conditions.Select(c => new
                {
                    c.Id,
                    c.ConditionType,
                    c.ConditionOperator,
                    c.Value1,
                    c.Value2
                })
            });
        }

        [HttpPost("coupons")]
        public async Task<IActionResult> CreateCoupon([FromBody] BusCouponRequestDto request)
        {
            // Step 1: Validate input
            var error = ValidateCouponRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            // Step 2: Normalize coupon code
            var normalizedCode = request.CouponCode?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(normalizedCode))
            {
                return BadRequest("Coupon code is required.");
            }

            var serviceType = string.IsNullOrWhiteSpace(request.Type) ? "bus" : request.Type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var existsHotel = await dbContext.HotelCoupons.AnyAsync(x => x.CouponCode == normalizedCode);
                if (existsHotel)
                {
                    return BadRequest($"Hotel coupon code '{normalizedCode}' already exists.");
                }

                var hotelCoupon = new HotelCoupon
                {
                    PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? "Coupon" : request.PromotionCategory.Trim(),
                    Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim(),
                    Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                    CouponCode = normalizedCode,
                    CouponType = NormalizeDiscountType(request.CouponType),
                    Value = request.Value,
                    MinBookingAmount = request.MinBookingAmount,
                    MaxDiscountAmount = request.MaxDiscountAmount ?? 0m,
                    StartDate = request.StartDate,
                    ExpiryDate = request.ExpiryDate,
                    UseLimit = request.UseLimit,
                    UsedCount = 0,
                    MaxUsagePerUser = request.MaxUsagePerUser,
                    Status = NormalizeStatus(request.Status),
                    IsAutoApply = request.IsAutoApply,
                    IsExclusive = request.IsExclusive,
                    Priority = request.Priority,
                    ImageUrl = request.ImageUrl,
                    IsFirstTimeUserOnly = request.IsFirstTimeUserOnly,
                    EntryDateUtc = DateTime.UtcNow,
                    Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
                };

                dbContext.HotelCoupons.Add(hotelCoupon);
                await dbContext.SaveChangesAsync();
                return CreatedAtAction(nameof(GetCouponById), new { id = hotelCoupon.Id, type = "hotel" }, hotelCoupon);
            }

            if (serviceType == "flight")
            {
                var existsFlight = await dbContext.FlightCoupons.AnyAsync(x => x.CouponCode == normalizedCode);
                if (existsFlight)
                {
                    return BadRequest($"Flight coupon code '{normalizedCode}' already exists.");
                }

                var flightCoupon = new FlightCoupon
                {
                    PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? "Coupon" : request.PromotionCategory.Trim(),
                    Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim(),
                    Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                    CouponCode = normalizedCode,
                    CouponType = NormalizeDiscountType(request.CouponType),
                    Value = request.Value,
                    MinBookingAmount = request.MinBookingAmount,
                    MaxDiscountAmount = request.MaxDiscountAmount,
                    StartDate = request.StartDate,
                    ExpiryDate = request.ExpiryDate,
                    UseLimit = request.UseLimit,
                    MaxUsagePerUser = request.MaxUsagePerUser,
                    IsAutoApply = request.IsAutoApply,
                    IsExclusive = request.IsExclusive,
                    Priority = request.Priority,
                    UsedCount = 0,
                    Status = NormalizeStatus(request.Status),
                    IsFirstTimeUserOnly = request.IsFirstTimeUserOnly,
                    EntryDateUtc = DateTime.UtcNow,
                    Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim(),
                    ImageUrl = request.ImageUrl
                };

                dbContext.FlightCoupons.Add(flightCoupon);
                await dbContext.SaveChangesAsync();
                return CreatedAtAction(nameof(GetCouponById), new { id = flightCoupon.Id, type = "flight" }, flightCoupon);
            }

            // Default: Bus coupon
            var exists = await dbContext.BusCoupons.AnyAsync(x => x.CouponCode == normalizedCode);
            if (exists)
            {
                return BadRequest($"Coupon code '{normalizedCode}' already exists.");
            }

            var now = DateTime.UtcNow;
            var coupon = new BusCoupon
            {
                PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? "Coupon" : request.PromotionCategory.Trim(),
                Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim(),
                Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                Value = request.Value,
                CouponType = NormalizeDiscountType(request.CouponType),
                CouponCode = normalizedCode,
                MaxDiscountAmount = request.MaxDiscountAmount,
                StartDate = request.StartDate,
                ExpiryDate = request.ExpiryDate,
                UseLimit = request.UseLimit,
                IsAutoApply = request.IsAutoApply,
                IsExclusive = request.IsExclusive,
                IsFirstTimeUserOnly = request.IsFirstTimeUserOnly,
                Priority = request.Priority,
                MaxUsagePerUser = request.MaxUsagePerUser,
                MinBookingAmount = request.MinBookingAmount,
                UsedCount = 0,
                Status = NormalizeStatus(request.Status),
                EntryDateUtc = now,
                Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim(),
                ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim()
            };

            dbContext.BusCoupons.Add(coupon);

            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return BadRequest("Coupon code already exists (duplicate detected at database level).");
            }

            return CreatedAtAction(nameof(GetCouponById), new { id = coupon.Id, type = "bus" }, coupon);
        }

        [HttpPut("coupons/{id:int}")]
        public async Task<IActionResult> UpdateCoupon(int id, [FromBody] BusCouponRequestDto request, [FromQuery] string? type = null)
        {
            var error = ValidateCouponRequest(request);
            if (error is not null)
            {
                return BadRequest(error);
            }

            var normalizedCode = request.CouponCode?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(normalizedCode))
            {
                return BadRequest("Coupon code is required.");
            }

            var serviceType = string.IsNullOrWhiteSpace(type) ? (string.IsNullOrWhiteSpace(request.Type) ? "bus" : request.Type) : type;
            serviceType = serviceType.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCoupon = await dbContext.HotelCoupons.FirstOrDefaultAsync(x => x.Id == id);
                if (hotelCoupon is null) return NotFound("Hotel coupon not found.");

                var existsHotel = await dbContext.HotelCoupons.AnyAsync(x => x.CouponCode == normalizedCode && x.Id != id);
                if (existsHotel) return BadRequest($"Hotel coupon code '{normalizedCode}' already exists.");

                hotelCoupon.PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? hotelCoupon.PromotionCategory : request.PromotionCategory.Trim();
                if (request.Title != null) hotelCoupon.Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
                if (request.Description != null) hotelCoupon.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
                hotelCoupon.CouponCode = normalizedCode;
                hotelCoupon.CouponType = NormalizeDiscountType(request.CouponType);
                hotelCoupon.Value = request.Value;
                hotelCoupon.MinBookingAmount = request.MinBookingAmount;
                hotelCoupon.MaxDiscountAmount = request.MaxDiscountAmount ?? 0m;
                hotelCoupon.StartDate = request.StartDate;
                hotelCoupon.ExpiryDate = request.ExpiryDate;
                hotelCoupon.UseLimit = request.UseLimit;
                hotelCoupon.MaxUsagePerUser = request.MaxUsagePerUser;
                hotelCoupon.Status = NormalizeStatus(request.Status);
                hotelCoupon.IsAutoApply = request.IsAutoApply;
                hotelCoupon.IsExclusive = request.IsExclusive;
                hotelCoupon.Priority = request.Priority;
                if (request.ImageUrl != null) hotelCoupon.ImageUrl = request.ImageUrl;
                hotelCoupon.IsFirstTimeUserOnly = request.IsFirstTimeUserOnly;
                hotelCoupon.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();

                await dbContext.SaveChangesAsync();
                return Ok(hotelCoupon);
            }

            if (serviceType == "flight")
            {
                var flightCoupon = await dbContext.FlightCoupons.FirstOrDefaultAsync(x => x.Id == id);
                if (flightCoupon is null) return NotFound("Flight coupon not found.");

                var existsFlight = await dbContext.FlightCoupons.AnyAsync(x => x.CouponCode == normalizedCode && x.Id != id);
                if (existsFlight) return BadRequest($"Flight coupon code '{normalizedCode}' already exists.");

                flightCoupon.PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? flightCoupon.PromotionCategory : request.PromotionCategory.Trim();
                if (request.Title != null) flightCoupon.Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
                if (request.Description != null) flightCoupon.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
                flightCoupon.CouponCode = normalizedCode;
                flightCoupon.CouponType = NormalizeDiscountType(request.CouponType);
                flightCoupon.Value = request.Value;
                flightCoupon.MinBookingAmount = request.MinBookingAmount;
                flightCoupon.MaxDiscountAmount = request.MaxDiscountAmount;
                flightCoupon.StartDate = request.StartDate;
                flightCoupon.ExpiryDate = request.ExpiryDate;
                flightCoupon.UseLimit = request.UseLimit;
                flightCoupon.MaxUsagePerUser = request.MaxUsagePerUser;
                flightCoupon.IsAutoApply = request.IsAutoApply;
                flightCoupon.IsExclusive = request.IsExclusive;
                flightCoupon.Priority = request.Priority;
                flightCoupon.Status = NormalizeStatus(request.Status);
                flightCoupon.IsFirstTimeUserOnly = request.IsFirstTimeUserOnly;
                flightCoupon.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
                if (request.ImageUrl != null) flightCoupon.ImageUrl = request.ImageUrl;

                await dbContext.SaveChangesAsync();
                return Ok(flightCoupon);
            }

            // Default: Bus coupon
            var coupon = await dbContext.BusCoupons.FirstOrDefaultAsync(x => x.Id == id);
            if (coupon is null)
            {
                return NotFound("Coupon not found.");
            }

            var exists = await dbContext.BusCoupons.AnyAsync(x => x.CouponCode == normalizedCode && x.Id != id);
            if (exists)
            {
                return BadRequest($"Coupon code '{normalizedCode}' already exists.");
            }

            coupon.PromotionCategory = string.IsNullOrWhiteSpace(request.PromotionCategory) ? "Coupon" : request.PromotionCategory.Trim();
            if (request.Title != null) coupon.Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
            if (request.Description != null) coupon.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            coupon.Value = request.Value;
            coupon.CouponType = NormalizeDiscountType(request.CouponType);
            coupon.CouponCode = normalizedCode;
            coupon.MaxDiscountAmount = request.MaxDiscountAmount;
            coupon.StartDate = request.StartDate;
            coupon.ExpiryDate = request.ExpiryDate;
            coupon.UseLimit = request.UseLimit;
            coupon.MaxUsagePerUser = request.MaxUsagePerUser;
            coupon.MinBookingAmount = request.MinBookingAmount;
            coupon.IsAutoApply = request.IsAutoApply;
            coupon.IsExclusive = request.IsExclusive;
            coupon.IsFirstTimeUserOnly = request.IsFirstTimeUserOnly;
            coupon.Priority = request.Priority;
            coupon.Status = NormalizeStatus(request.Status);
            coupon.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
            if (request.ImageUrl != null)
            {
                coupon.ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim();
            }

            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                if (ex.InnerException is MySqlConnector.MySqlException mysqlEx && mysqlEx.Number == 1062)
                {
                    return BadRequest("Coupon code already exists (duplicate detected at database level).");
                }
                throw;
            }

            return Ok(coupon);
        }

        // =========================================================================
        // COUPON CONDITION ENDPOINTS (Authoritative Condition Settings: DayOfWeek Only)
        // =========================================================================
        [HttpGet("coupons/{couponId:int}/conditions")]
        [HttpGet("discounts/{couponId:int}/conditions")]
        public async Task<IActionResult> GetCouponConditions(int couponId, [FromQuery] string? type = "bus")
        {
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCoupon = await dbContext.HotelCoupons.AsNoTracking().FirstOrDefaultAsync(x => x.Id == couponId);
                if (hotelCoupon == null) return NotFound("Hotel coupon not found.");

                var conditions = await dbContext.HotelCouponConditions
                    .AsNoTracking()
                    .Where(x => x.HotelCouponId == couponId)
                    .ToListAsync();
                return Ok(conditions);
            }

            if (serviceType == "flight")
            {
                var flightCoupon = await dbContext.FlightCoupons.AsNoTracking().FirstOrDefaultAsync(x => x.Id == couponId);
                if (flightCoupon == null) return NotFound("Flight coupon not found.");

                var conditions = await dbContext.FlightCouponConditions
                    .AsNoTracking()
                    .Where(x => x.FlightCouponId == couponId)
                    .ToListAsync();
                return Ok(conditions);
            }

            var coupon = await dbContext.BusCoupons.AsNoTracking().FirstOrDefaultAsync(x => x.Id == couponId);
            if (coupon == null)
            {
                return NotFound("Coupon not found.");
            }

            var busConditions = await dbContext.BusCouponConditions
                .AsNoTracking()
                .Where(x => x.BusCouponId == couponId)
                .ToListAsync();

            return Ok(busConditions);
        }

        [HttpPost("coupons/{couponId:int}/conditions")]
        [HttpPost("discounts/{couponId:int}/conditions")]
        public async Task<IActionResult> CreateCouponCondition(int couponId, [FromBody] CreateBusCouponConditionDto request, [FromQuery] string? type = "bus")
        {
            if (string.IsNullOrWhiteSpace(request.ConditionType) || string.IsNullOrWhiteSpace(request.Value1))
            {
                return BadRequest("ConditionType and Value1 are required.");
            }

            var trimmedType = request.ConditionType.Trim();
            if (!trimmedType.Equals("DayOfWeek", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Only 'DayOfWeek' condition type is supported.");
            }

            var trimmedVal1 = request.Value1.Trim();
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCoupon = await dbContext.HotelCoupons.FirstOrDefaultAsync(x => x.Id == couponId);
                if (hotelCoupon == null) return NotFound("Hotel coupon not found.");

                var existingHotelCond = await dbContext.HotelCouponConditions
                    .FirstOrDefaultAsync(x => x.HotelCouponId == couponId && x.ConditionType == "DayOfWeek");

                if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
                {
                    if (existingHotelCond != null)
                    {
                        dbContext.HotelCouponConditions.Remove(existingHotelCond);
                        await dbContext.SaveChangesAsync();
                    }
                    return Ok(new { message = "Condition 'DayOfWeek' set to ALL (unrestricted)." });
                }

                if (existingHotelCond != null)
                {
                    existingHotelCond.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
                    existingHotelCond.Value1 = trimmedVal1;
                    existingHotelCond.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();
                    await dbContext.SaveChangesAsync();
                    return Ok(existingHotelCond);
                }

                var hotelCond = new HotelCouponCondition
                {
                    HotelCouponId = couponId,
                    ConditionType = "DayOfWeek",
                    ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim(),
                    Value1 = trimmedVal1,
                    Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim()
                };
                dbContext.HotelCouponConditions.Add(hotelCond);
                await dbContext.SaveChangesAsync();
                return Ok(hotelCond);
            }

            if (serviceType == "flight")
            {
                var flightCoupon = await dbContext.FlightCoupons.FirstOrDefaultAsync(x => x.Id == couponId);
                if (flightCoupon == null) return NotFound("Flight coupon not found.");

                var existingFlightCond = await dbContext.FlightCouponConditions
                    .FirstOrDefaultAsync(x => x.FlightCouponId == couponId && x.ConditionType == "DayOfWeek");

                if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
                {
                    if (existingFlightCond != null)
                    {
                        dbContext.FlightCouponConditions.Remove(existingFlightCond);
                        await dbContext.SaveChangesAsync();
                    }
                    return Ok(new { message = "Condition 'DayOfWeek' set to ALL (unrestricted)." });
                }

                if (existingFlightCond != null)
                {
                    existingFlightCond.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
                    existingFlightCond.Value1 = trimmedVal1;
                    existingFlightCond.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();
                    await dbContext.SaveChangesAsync();
                    return Ok(existingFlightCond);
                }

                var flightCond = new FlightCouponCondition
                {
                    FlightCouponId = couponId,
                    ConditionType = "DayOfWeek",
                    ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim(),
                    Value1 = trimmedVal1,
                    Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim()
                };
                dbContext.FlightCouponConditions.Add(flightCond);
                await dbContext.SaveChangesAsync();
                return Ok(flightCond);
            }

            // Default: Bus
            var coupon = await dbContext.BusCoupons.FirstOrDefaultAsync(x => x.Id == couponId);
            if (coupon == null)
            {
                return NotFound("Coupon not found.");
            }

            var existing = await dbContext.BusCouponConditions
                .FirstOrDefaultAsync(x => x.BusCouponId == couponId && x.ConditionType == "DayOfWeek");

            if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                if (existing != null)
                {
                    dbContext.BusCouponConditions.Remove(existing);
                    await dbContext.SaveChangesAsync();
                }
                return Ok(new { message = "Condition 'DayOfWeek' set to ALL (unrestricted)." });
            }

            if (existing != null)
            {
                existing.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
                existing.Value1 = trimmedVal1;
                existing.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();
                await dbContext.SaveChangesAsync();
                return Ok(existing);
            }

            var condition = new BusCouponCondition
            {
                BusCouponId = couponId,
                ConditionType = "DayOfWeek",
                ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim(),
                Value1 = trimmedVal1,
                Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim()
            };

            dbContext.BusCouponConditions.Add(condition);
            await dbContext.SaveChangesAsync();

            return Ok(condition);
        }

        [HttpPut("coupons/conditions/{conditionId:int}")]
        [HttpPut("discounts/conditions/{conditionId:int}")]
        public async Task<IActionResult> UpdateCouponCondition(int conditionId, [FromBody] UpdateBusCouponConditionDto request, [FromQuery] string? type = "bus")
        {
            if (string.IsNullOrWhiteSpace(request.ConditionType) || string.IsNullOrWhiteSpace(request.Value1))
            {
                return BadRequest("ConditionType and Value1 are required.");
            }

            var trimmedType = request.ConditionType.Trim();
            if (!trimmedType.Equals("DayOfWeek", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Only 'DayOfWeek' condition type is supported.");
            }

            var trimmedVal1 = request.Value1.Trim();
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCond = await dbContext.HotelCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
                if (hotelCond == null) return NotFound("Coupon condition not found.");

                if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
                {
                    dbContext.HotelCouponConditions.Remove(hotelCond);
                    await dbContext.SaveChangesAsync();
                    return Ok(new { message = "Condition 'DayOfWeek' removed and set to ALL (unrestricted)." });
                }

                hotelCond.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
                hotelCond.Value1 = trimmedVal1;
                hotelCond.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();
                await dbContext.SaveChangesAsync();
                return Ok(hotelCond);
            }

            if (serviceType == "flight")
            {
                var flightCond = await dbContext.FlightCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
                if (flightCond == null) return NotFound("Coupon condition not found.");

                if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
                {
                    dbContext.FlightCouponConditions.Remove(flightCond);
                    await dbContext.SaveChangesAsync();
                    return Ok(new { message = "Condition 'DayOfWeek' removed and set to ALL (unrestricted)." });
                }

                flightCond.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
                flightCond.Value1 = trimmedVal1;
                flightCond.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();
                await dbContext.SaveChangesAsync();
                return Ok(flightCond);
            }

            var condition = await dbContext.BusCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
            if (condition == null)
            {
                return NotFound("Coupon condition not found.");
            }

            if (string.Equals(trimmedVal1, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                dbContext.BusCouponConditions.Remove(condition);
                await dbContext.SaveChangesAsync();
                return Ok(new { message = "Condition 'DayOfWeek' removed and set to ALL (unrestricted)." });
            }

            condition.ConditionOperator = string.IsNullOrWhiteSpace(request.ConditionOperator) ? "Equals" : request.ConditionOperator.Trim();
            condition.Value1 = trimmedVal1;
            condition.Value2 = string.IsNullOrWhiteSpace(request.Value2) ? null : request.Value2.Trim();

            await dbContext.SaveChangesAsync();
            return Ok(condition);
        }

        [HttpDelete("coupons/conditions/{conditionId:int}")]
        [HttpDelete("discounts/conditions/{conditionId:int}")]
        public async Task<IActionResult> DeleteCouponCondition(int conditionId, [FromQuery] string? type = "bus")
        {
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCond = await dbContext.HotelCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
                if (hotelCond == null) return NotFound("Coupon condition not found.");
                dbContext.HotelCouponConditions.Remove(hotelCond);
                await dbContext.SaveChangesAsync();
                return Ok(new { message = "Condition deleted successfully." });
            }

            if (serviceType == "flight")
            {
                var flightCond = await dbContext.FlightCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
                if (flightCond == null) return NotFound("Coupon condition not found.");
                dbContext.FlightCouponConditions.Remove(flightCond);
                await dbContext.SaveChangesAsync();
                return Ok(new { message = "Condition deleted successfully." });
            }

            var condition = await dbContext.BusCouponConditions.FirstOrDefaultAsync(x => x.Id == conditionId);
            if (condition == null)
            {
                return NotFound("Coupon condition not found.");
            }

            dbContext.BusCouponConditions.Remove(condition);
            await dbContext.SaveChangesAsync();
            return Ok(new { message = "Condition deleted successfully." });
        }

        [HttpDelete("coupons/{id:int}")]
        public async Task<IActionResult> DeleteCoupon(int id, [FromQuery] string? type = "bus")
        {
            var serviceType = string.IsNullOrWhiteSpace(type) ? "bus" : type.Trim().ToLowerInvariant();

            if (serviceType == "hotel")
            {
                var hotelCoupon = await dbContext.HotelCoupons.FirstOrDefaultAsync(x => x.Id == id);
                if (hotelCoupon is null) return NotFound("Hotel coupon not found.");
                dbContext.HotelCoupons.Remove(hotelCoupon);
                await dbContext.SaveChangesAsync();
                return Ok(new { message = "Hotel coupon deleted." });
            }

            if (serviceType == "flight")
            {
                var flightCoupon = await dbContext.FlightCoupons.FirstOrDefaultAsync(x => x.Id == id);
                if (flightCoupon is null) return NotFound("Flight coupon not found.");
                dbContext.FlightCoupons.Remove(flightCoupon);
                await dbContext.SaveChangesAsync();
                return Ok(new { message = "Flight coupon deleted." });
            }

            var coupon = await dbContext.BusCoupons
                .FirstOrDefaultAsync(x => x.Id == id);

            if (coupon is null)
            {
                return NotFound("Coupon not found.");
            }

            dbContext.BusCoupons.Remove(coupon);

            await dbContext.SaveChangesAsync();

            return Ok(new
            {
                message = "Coupon deleted."
            });
        }
        [HttpGet("coupons/used")]
        public async Task<IActionResult> GetUsedCoupons(
     [FromQuery] string? couponCode,
     [FromQuery] string? userId,
     [FromQuery] int limit = 200)
        {
            if (limit <= 0)
                return BadRequest("limit must be greater than 0.");

            limit = Math.Min(limit, 500);

            var queryable = dbContext.BusCouponUsages.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                var normalized = couponCode.Trim().ToUpperInvariant();
                queryable = queryable.Where(x => x.CouponCode == normalized);
            }

            if (!string.IsNullOrWhiteSpace(userId))
            {
                queryable = queryable.Where(x => x.UserId == userId);
            }

            var rows = await queryable
                .OrderByDescending(x => x.UsedAtUtc)
                .Take(limit)
                .ToListAsync();

            var response = rows.Select(x => new
            {
                x.Id,
                BookingId = x.BusReservationId,
                x.CouponCode,
                x.UserId, // ✅ FIXED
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
            var row = await dbContext.BusConvenienceFees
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
        public async Task<IActionResult> UpdateConvenienceFee([FromBody] BusConvenienceFeeRequestDto request)
        {
            if (request == null)
            {
                return BadRequest("Request payload is required.");
            }

            if (request.FeeInr < 0)
            {
                return BadRequest("Fee must be greater than or equal to 0.");
            }

            var now = DateTime.UtcNow;
            var row = await dbContext.BusConvenienceFees.FirstOrDefaultAsync();
            if (row is null)
            {
                row = new BusConvenienceFee
                {
                    FeeInr = request.FeeInr,
                    EntryDateUtc = now,
                    UpdateDateUtc = now,
                    UpdatedBy = NormalizeUpdatedBy(request.UpdatedBy),
                    Status = NormalizeStatus(request.Status)
                };
                dbContext.BusConvenienceFees.Add(row);
            }
            else
            {
                row.FeeInr = request.FeeInr;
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
            var rows = await dbContext.BusReservations
                .AsNoTracking()
                .Include(x => x.BusBooking)
                .Where(x => x.Status == "Cancelled")
                .OrderByDescending(x => x.CancelledAtUtc)
                .Take(limit)
                .ToListAsync();

            var bookingReferences = rows
                .Select(x => x.BookingReference)
                .Where(r => !string.IsNullOrEmpty(r))
                .Distinct()
                .ToList();

            var bookingCancellations = bookingReferences.Count > 0
                ? await dbContext.BookingCancellations
                    .AsNoTracking()
                    .Where(c => c.BookingType == "Bus" && bookingReferences.Contains(c.BookingReference))
                    .OrderByDescending(c => c.CreatedAtUtc)
                    .ToListAsync()
                : new List<BookingCancellation>();

            var cancellationLookup = bookingCancellations
                .GroupBy(c => c.BookingReference)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var response = rows
                .Where(x => x.BusBooking != null)
                .Select(x =>
                {
                    var bus = x.BusBooking!;
                    var departIst = bus.DepartureTime;
                    var journeyDateIst = DateOnly.FromDateTime(departIst);
                    var cancellationCharge = x.CancellationChargeInr ?? 0m;
                    var refundAmount = x.RefundAmountInr ?? Math.Max(0m, x.TotalPriceInr - cancellationCharge);
                    var segment = $"{bus.FromCity} - {bus.ToCity}";

                    cancellationLookup.TryGetValue(x.BookingReference, out var cancellation);
                    var resolvedRefundStatus = CancellationStatusMapper.ResolveRefundStatus(
                        cancellation?.RefundStatus,
                        cancellation?.Status,
                        refundAmount);

                    var (cleanPnr, opPnr) = ResolvePnrAndOperatorPnr(x.Pnr, x.SrdvBookingId, x.SrdvBookingResponseJson);
                    var totalFare = x.TotalPriceInr;
                    var netFare = x.NetFareInr;
                    var customerRetained = Math.Max(0m, totalFare - refundAmount);
                    var supplierCancellation = cancellation != null && cancellation.SupplierCancellationCharge > 0 ? cancellation.SupplierCancellationCharge : cancellationCharge;
                    var supplierRefund = cancellation != null && cancellation.SupplierRefundAmount > 0 ? cancellation.SupplierRefundAmount : Math.Max(0m, netFare - supplierCancellation);
                    var supplierRetained = Math.Max(0m, netFare - supplierRefund);
                    var calculatedProfit = Math.Round(customerRetained - supplierRetained, 2);

                    return new AdminBusCancellationRequestDto
                    {
                        Id = x.Id,
                        BookingId = x.Id,
                        TicketNo = x.BookingReference,
                        Pnr = cleanPnr,
                        OperatorPnr = opPnr,
                        RequestDateUtc = x.CancelledAtUtc.HasValue ? DateTime.SpecifyKind(x.CancelledAtUtc.Value, DateTimeKind.Utc) : (DateTime?)null,
                        Segment = segment,
                        JourneyDate = journeyDateIst,
                        BusOperator = bus.OperatorName,
                        BusType = bus.BusType,
                        Customer = x.PassengerName,
                        CustomerPhone = x.PassengerPhone,
                        CustomerEmail = x.PassengerEmail,
                        Status = x.Status,
                        CustomerRefundAmountInr = refundAmount,
                        AdminRefundAmountInr = refundAmount,
                        TotalFare = totalFare,
                        NetFare = netFare,
                        Profit = calculatedProfit,
                        CalculatedProfit = calculatedProfit,
                        Remark = x.CancellationReason,
                        Details = new AdminBusCancellationDetailsDto
                        {
                            CancellationStatus = x.Status,
                            CustomerRefundStatus = resolvedRefundStatus,
                            AdminRefundStatus = resolvedRefundStatus,
                            CustomerRefundAmountInr = refundAmount,
                            CustomerCancellationChargeInr = cancellationCharge,
                            CustomerServiceChargeInr = 0m,
                            AdminRefundAmountInr = refundAmount,
                        TotalFare = totalFare,
                        NetFare = netFare,
                        Profit = calculatedProfit,
                        CalculatedProfit = calculatedProfit,
                            AdminCancellationChargeInr = cancellationCharge,
                            AdminServiceChargeInr = 0m,
                            SupplierRemark = null,
                            CustomerRemark = x.CancellationReason,
                            AdminRemark = null
                        }
                    };
                })
                .ToList();

            return Ok(response);
        }

        [HttpPut("cancellations/{id:int}")]
        public async Task<IActionResult> UpdateCancellation(int id, [FromBody] BusCancellationRequestUpdateDto request)
        {
            if (request is null)
            {
                return BadRequest("Request body is required.");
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

            var row = await dbContext.BusReservations.FirstOrDefaultAsync(x => x.Id == id);
            if (row is null)
            {
                return NotFound("Bus cancellation record not found.");
            }

            row.CancellationChargeInr = request.CustomerCancellationChargeInr;
            row.RefundAmountInr = request.CustomerRefundAmountInr;
            if (!string.IsNullOrWhiteSpace(request.AdminRemark))
            {
                row.CancellationReason = request.AdminRemark;
            }

            await dbContext.SaveChangesAsync();
            return Ok(row);
        }

        [HttpGet("searches")]
        public async Task<IActionResult> GetSearchHistory([FromQuery] int limit = 200)
        {
            if (limit <= 0)
            {
                return BadRequest("limit must be greater than 0.");
            }

            limit = Math.Min(limit, 500);
            var rows = await dbContext.BusSearchLogs
                .AsNoTracking()
                .OrderByDescending(x => x.SearchedAtUtc)
                .Take(limit)
                .ToListAsync();

            var response = rows.Select(x => new
            {
                x.Id,
                x.UserId,
                x.UserOrGuestId,
                x.IsGuest,
                FromCity = srdvBusService.MapCityCodeToName(x.FromCity),
                ToCity = srdvBusService.MapCityCodeToName(x.ToCity),
                x.JourneyDate,
                SearchedAtUtc = DateTime.SpecifyKind(x.SearchedAtUtc, DateTimeKind.Utc),
                SearchedAtIst = IndiaTimeHelper.ToIstOffset(x.SearchedAtUtc)
            });

            return Ok(response);
        }

        private static string? ValidateMarkupRequest(BusMarkupRequestDto request)
        {
            if (request == null)
            {
                return "Request payload is required.";
            }

            if (string.IsNullOrWhiteSpace(request.SeatType))
            {
                return "SeatType is required.";
            }

            if (request.Value <= 0)
            {
                return "Value must be greater than 0.";
            }

            if (string.IsNullOrWhiteSpace(request.MarkupType))
            {
                return "MarkupType is required.";
            }

            var allowedTypes = new[] { "Percentage", "Fixed" };
            if (!allowedTypes.Contains(request.MarkupType.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return $"MarkupType must be one of: {string.Join(", ", allowedTypes)}.";
            }

            if (string.IsNullOrWhiteSpace(request.UpdatedBy))
            {
                return "UpdatedBy is required.";
            }

            return null;
        }

        private static string? ValidateGstRequest(BusGstRequestDto request)
        {
            if (request == null)
            {
                return "Request payload is required.";
            }

            if (string.IsNullOrWhiteSpace(request.GstCategory))
            {
                return "GstCategory is required.";
            }

            if (request.GstPercent <= 0)
            {
                return "GstPercent must be greater than 0.";
            }

            if (string.IsNullOrWhiteSpace(request.UpdatedBy))
            {
                return "UpdatedBy is required.";
            }

            return null;
        }



        private static string? ValidateCouponRequest(BusCouponRequestDto request)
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
            if (request.MaxUsagePerUser < 0)
            {
                return "MaxUsagePerUser must be greater than or equal to 0.";
            }
            if (request.MinBookingAmount < 0)
            {
                return "MinBookingAmount must be >= 0.";
            }

            if (!string.IsNullOrWhiteSpace(request.Type) &&
                !string.Equals(request.Type, "bus", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Type, "hotel", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.Type, "flight", StringComparison.OrdinalIgnoreCase))
            {
                return "Type must be one of: bus, hotel, flight.";
            }

            if (!string.IsNullOrWhiteSpace(request.ImageUrl))
            {
                if (request.ImageUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    return "Please provide a valid image URL instead of raw Base64 image data.";
                }

                var allowedExtensions = new[] 
                { 
                    ".jpg", ".jpeg", ".png", ".webp", ".gif", 
                    ".svg", ".bmp", ".tif", ".tiff", ".ico", ".avif" 
                };
                
                bool isValidFormat = false;
                foreach (var ext in allowedExtensions)
                {
                    if (request.ImageUrl.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        isValidFormat = true;
                        break;
                    }
                }

                if (!isValidFormat)
                {
                    return "ImageUrl must be a valid image format (e.g., .jpg, .png, .webp).";
                }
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

        [HttpGet("bookings/all")]
        public async Task<IActionResult> GetAllBusBookings(
     [FromQuery] string? passengerPhone,
     [FromQuery] string? status)
        {
            var queryable = dbContext.BusReservations
                .AsNoTracking()
                .Include(x => x.BusBooking)
                .AsQueryable();

            // Exclude cancelled bookings at DB query level (only active/confirmed bookings should be fetched)
            queryable = queryable.Where(x => x.CancelledAtUtc == null &&
                                             x.Status != "Cancelled" &&
                                             x.Status != "CancellationPending" &&
                                             x.Status != "PartiallyCancelled" &&
                                             (x.Status == null || !x.Status.Contains("Cancel")));

            if (!string.IsNullOrWhiteSpace(passengerPhone))
            {
                var phone = passengerPhone.Trim();

                queryable = queryable.Where(x =>
                    EF.Functions.Like(x.PassengerPhone, phone));
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                var normalizedStatus = status.Trim();
                if (!normalizedStatus.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    if (normalizedStatus.Equals("Booked", StringComparison.OrdinalIgnoreCase) ||
                        normalizedStatus.Equals("Success", StringComparison.OrdinalIgnoreCase) ||
                        normalizedStatus.Equals("Confirmed", StringComparison.OrdinalIgnoreCase))
                    {
                        queryable = queryable.Where(x => x.Status == "Booked" || x.Status == "SUCCESS" || x.Status == "Confirmed" || x.Status == "Success");
                    }
                    else if (!normalizedStatus.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        queryable = queryable.Where(x => EF.Functions.Like(x.Status, normalizedStatus));
                    }
                }
            }

            var bookings = await queryable
                .OrderByDescending(x => x.BookedAtUtc)
                .Take(500)
                .ToListAsync();

            var bookingIds = bookings
                .Select(x => x.Id)
                .ToList();

            var passengers = await dbContext.BusReservationPassengers
                .AsNoTracking()
                .Where(x => bookingIds.Contains(x.BusReservationId))
                .OrderBy(x => x.Id)
                .ToListAsync();

            var passengersByBooking = passengers
                .GroupBy(x => x.BusReservationId)
                .ToDictionary(
                    x => x.Key,
                    x => (IReadOnlyList<BusReservationPassenger>)x.ToList());

            var payments = await dbContext.Payments
                .AsNoTracking()
                .Where(p => p.BookingType == "Bus" && p.BookingReferenceId != null && bookingIds.Contains(p.BookingReferenceId.Value))
                .ToListAsync();

            var paymentsByBooking = payments
                .GroupBy(p => p.BookingReferenceId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(p => p.CreatedAt).FirstOrDefault());

            var response = bookings
                .Select(x =>
                {
                    if (!passengersByBooking.TryGetValue(
                        x.Id,
                        out var passengerRows))
                    {
                        passengerRows =
                            Array.Empty<BusReservationPassenger>();
                    }

                    paymentsByBooking.TryGetValue(x.Id, out var payment);
                    var resolvedPaymentMethod = PickNBook.Api.Helpers.PaymentMethodHelper.ResolvePaymentMethod(
                        payment?.PaymentMethod ?? x.PaymentMethod,
                        payment?.GatewayPaymentMethod,
                        payment?.WalletUsedAmount ?? x.WalletPaidAmount,
                        payment?.GatewayPaidAmount ?? x.GatewayPaidAmount);

                    var (cleanPnr, opPnr) = ResolvePnrAndOperatorPnr(x.Pnr, x.SrdvBookingId, x.SrdvBookingResponseJson);

                    decimal srdvMargin = passengerRows.Sum(p =>
                        (p.PublishedFareInr.HasValue && p.OfferedFareInr.HasValue && p.PublishedFareInr.Value > p.OfferedFareInr.Value)
                            ? (p.PublishedFareInr.Value - p.OfferedFareInr.Value)
                            : 0m);

                    var totalDiscount = x.DiscountAmountInr > 0 ? x.DiscountAmountInr : (x.AutoDiscountAmountInr + x.CouponDiscountAmountInr + x.FeaturedOfferDiscountAmount);

                    if (srdvMargin == 0m && x.CustomerFareInr > 0m && x.NetFareInr > 0m)
                    {
                        var inferred = x.CustomerFareInr - x.MarkupAmountInr - x.NetFareInr;
                        if (inferred > 0m) srdvMargin = inferred;
                    }
                    else if (srdvMargin == 0m && x.TotalPriceInr > x.NetFareInr)
                    {
                        var inferred = (x.TotalPriceInr - x.ConvenienceFeeInr + totalDiscount) - x.MarkupAmountInr - x.NetFareInr;
                        if (inferred > 0m) srdvMargin = inferred;
                    }

                    decimal calculatedProfit;
                    if (string.Equals(x.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        var customerRetained = x.TotalPriceInr - (x.RefundAmountInr ?? 0m);
                        var supplierRetained = Math.Max(0m, x.NetFareInr - (x.RefundAmountInr ?? 0m));
                        calculatedProfit = Math.Round(customerRetained - supplierRetained, 2);
                    }
                    else
                    {
                        var directProfit = srdvMargin + x.MarkupAmountInr + x.ConvenienceFeeInr - totalDiscount;
                        calculatedProfit = Math.Round(directProfit, 2);
                    }

                    decimal resolvedBaseFare = x.BaseFareInr > 0 ? x.BaseFareInr : passengerRows.Sum(p => p.BaseFareInr);
                    decimal resolvedTax = x.TaxInr > 0 ? x.TaxInr : passengerRows.Sum(p => p.TaxInr ?? 0m);
                    decimal resolvedTaxableFare = x.TaxableFareInr > 0 ? x.TaxableFareInr : (resolvedBaseFare > 0 ? resolvedBaseFare : (x.NetFareInr > 0 ? x.NetFareInr : x.CustomerFareInr));
                    decimal resolvedGstAmount = x.GstAmountInr > 0 ? x.GstAmountInr : passengerRows.Sum(p => p.GstAmountInr ?? 0m);
                    if (resolvedGstAmount == 0m && resolvedTax > 0m) resolvedGstAmount = resolvedTax;

                    return new
                    {
                        x.Id,
                        x.BookingReference,
                        Pnr = cleanPnr,
                        OperatorPnr = opPnr,
                        SrdvBookingId = x.SrdvBookingId,
                        TicketNo = x.SrdvTicketNo,
                        x.Status,

                        PaymentStatus = payment?.Status,
                        RefundStatus = payment?.RefundStatus,
                        FulfillmentStatus = payment?.FulfillmentStatus,

                        PassengerName = x.PassengerName,
                        PassengerPhone = x.PassengerPhone,
                        PassengerEmail = x.PassengerEmail,

                        x.TotalPriceInr,
                        x.CustomerFareInr,
                        x.NetFareInr,

                        x.DiscountAmountInr,
                        x.AutoDiscountAmountInr,
                        x.CouponDiscountAmountInr,

                        x.ConvenienceFeeInr,
                        BaseFareInr = resolvedBaseFare,
                        TaxInr = resolvedTax,
                        TaxableFareInr = resolvedTaxableFare,
                        GstAmountInr = resolvedGstAmount,
                        x.MarkupAmountInr,
                        x.CancellationChargeInr,
                        x.RefundAmountInr,
                        x.CancellationReason,

                        ProfitInr = calculatedProfit,
                        CalculatedProfit = calculatedProfit,
                        SrdvMarginInr = srdvMargin,
                        CommercialMargin = srdvMargin,
                        SrdvCommercialMargin = srdvMargin,

                        PaymentMethod = resolvedPaymentMethod,
                        Method = resolvedPaymentMethod,
                        GatewayPaymentMethod = payment?.GatewayPaymentMethod,

                        x.CouponCode,
                        x.AutoPromotionCode,

                        BookedAtUtc = DateTime.SpecifyKind(x.BookedAtUtc, DateTimeKind.Utc),
                        BookingDateUtc = DateTime.SpecifyKind(x.BookedAtUtc, DateTimeKind.Utc),
                        BookingDateIst = PickNBook.Api.Helpers.IndiaTimeHelper.ToIst(x.BookedAtUtc),
                        CancelledAtUtc = x.CancelledAtUtc.HasValue ? DateTime.SpecifyKind(x.CancelledAtUtc.Value, DateTimeKind.Utc) : (DateTime?)null,
                        CancelledAtIst = x.CancelledAtUtc.HasValue ? PickNBook.Api.Helpers.IndiaTimeHelper.ToIst(x.CancelledAtUtc.Value) : (DateTime?)null,

                        Bus = x.BusBooking != null ? new
                        {
                            x.BusBooking.Id,
                            x.BusBooking.BusNumber,
                            x.BusBooking.OperatorName,
                            x.BusBooking.BusType,
                            x.BusBooking.FromCity,
                            x.BusBooking.ToCity,
                            DepartureTime = PickNBook.Api.Helpers.IndiaTimeHelper.ToUtcFromIst(x.BusBooking.DepartureTime),
                            DepartureTimeIst = x.BusBooking.DepartureTime,
                            ArrivalTime = PickNBook.Api.Helpers.IndiaTimeHelper.ToUtcFromIst(x.BusBooking.ArrivalTime),
                            ArrivalTimeIst = x.BusBooking.ArrivalTime,
                            JourneyDateIst = DateOnly.FromDateTime(x.BusBooking.DepartureTime)
                        } : null,

                        Passengers = passengerRows.Select(p => new
                        {
                            p.Id,
                            p.FullName,
                            p.Gender,
                            p.SeatNumber,
                            p.Age
                        })
                    };
                })
                .ToList();

            return Ok(response);
        }

        [HttpGet("srdv-wallet/balance")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> GetSrdvMasterWalletBalance([FromQuery] decimal? requiredAmount = null)
        {
            try
            {
                var ip = HttpContext.GetClientIpAddress();
                var balance = await srdvBusService.GetSrdvMasterWalletBalanceAsync(ip);

                var alertService = HttpContext.RequestServices.GetService<PickNBook.Api.Services.Interfaces.ISrdvWalletAlertService>();
                if (alertService != null && balance?.IsSuccess == true && balance.AvailableBalance.HasValue)
                {
                    _ = alertService.EvaluateAndAlertAsync(balance.AvailableBalance.Value, "Bus");
                }

                if (!balance.IsSuccess || balance.AvailableBalance == null || balance.AvailableBalance <= 0)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        success = false,
                        message = "Network error, please try again",
                        errorCode = "INSUFFICIENT_FUNDS"
                    });
                }

                if (requiredAmount.HasValue && requiredAmount.Value > 0 && balance.AvailableBalance.Value < requiredAmount.Value)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        success = false,
                        message = "Network error, please try again",
                        errorCode = "INSUFFICIENT_FUNDS"
                    });
                }

                return Ok(balance);
            }
            catch (Exception ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    success = false,
                    message = "Network error, please try again",
                    error = ex.Message
                });
            }
        }

        [HttpGet("srdv-wallet/log")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> GetSrdvMasterWalletLog()
        {
            try
            {
                var ip = HttpContext.GetClientIpAddress();
                var rawJson = await srdvBusService.GetSrdvMasterWalletLogAsync(ip);
                return Content(rawJson, "application/json");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error fetching SRDV wallet log", error = ex.Message });
            }
        }

        [HttpPost("bookings/{id:int}/send-boarding-reminder")]
        public Task<IActionResult> SendBoardingReminder(int id)
        {
            return Task.FromResult<IActionResult>(BadRequest(new 
            { 
                message = "Bus boarding reminder functionality has been permanently decommissioned." 
            }));
        }

        private static (string Pnr, string? OperatorPnr) ResolvePnrAndOperatorPnr(string? pnr, string? srdvBookingId, string? srdvBookingResponseJson)
        {
            string cleanPnr = pnr ?? string.Empty;
            string? opPnr = null;

            if (!string.IsNullOrWhiteSpace(srdvBookingResponseJson))
            {
                try
                {
                    using var sDoc = System.Text.Json.JsonDocument.Parse(srdvBookingResponseJson);
                    if (sDoc.RootElement.TryGetProperty("Result", out var rElem) && rElem.TryGetProperty("TravelOperatorPNR", out var topElem))
                    {
                        var rawTop = topElem.GetString();
                        if (!string.IsNullOrWhiteSpace(rawTop))
                        {
                            opPnr = rawTop.Trim();
                        }
                    }
                    else if (sDoc.RootElement.TryGetProperty("TravelOperatorPNR", out var rootTopElem))
                    {
                        var rawTop = rootTopElem.GetString();
                        if (!string.IsNullOrWhiteSpace(rawTop))
                        {
                            opPnr = rawTop.Trim();
                        }
                    }
                }
                catch { }
            }

            bool pnrIsOperator = !string.IsNullOrWhiteSpace(cleanPnr) && (cleanPnr.StartsWith("TS", StringComparison.OrdinalIgnoreCase) || cleanPnr.StartsWith("IC", StringComparison.OrdinalIgnoreCase) || cleanPnr.Length > 15);
            bool srdvIsOperator = !string.IsNullOrWhiteSpace(srdvBookingId) && (srdvBookingId.StartsWith("TS", StringComparison.OrdinalIgnoreCase) || srdvBookingId.StartsWith("IC", StringComparison.OrdinalIgnoreCase) || srdvBookingId.Length > 15);

            if (string.IsNullOrWhiteSpace(opPnr))
            {
                if (pnrIsOperator)
                {
                    opPnr = cleanPnr;
                }
                else if (srdvIsOperator)
                {
                    opPnr = srdvBookingId;
                }
            }

            // User requirement: In api/admin/bus/bookings/all, TravelOperatorPNR should be displayed for PNR/Status
            string displayPnr = !string.IsNullOrWhiteSpace(opPnr) ? opPnr : cleanPnr;

            return (displayPnr, opPnr ?? displayPnr);
        }

        [HttpGet("bookings/{id}/voucher")]
        public async Task<IActionResult> DownloadVoucher(string id)
        {
            int? parsedId = int.TryParse(id, out int bid) ? bid : null;
            var booking = await dbContext.BusReservations
                .AsNoTracking()
                .Include(x => x.BusBooking)
                .FirstOrDefaultAsync(x => (parsedId.HasValue && x.Id == parsedId.Value || x.BookingReference == id || x.Pnr == id));

            if (booking is null)
            {
                return NotFound(new { message = "Bus booking not found." });
            }

            var bus = booking.BusBooking ?? new BusBooking
            {
                FromCity = "Unknown",
                ToCity = "Unknown",
                OperatorName = "Bus Operator",
                BusType = "Bus",
                DepartureTime = booking.BookedAtUtc,
                ArrivalTime = booking.BookedAtUtc.AddHours(4),
                BusNumber = "N/A"
            };

            try
            {
                var passengers = await dbContext.BusReservationPassengers
                    .AsNoTracking()
                    .Where(x => x.BusReservationId == booking.Id)
                    .OrderBy(x => x.Id)
                    .ToListAsync();

                var emailReq = new SendBusTicketEmailRequest
                {
                    ToEmail = booking.PassengerEmail ?? "",
                    PassengerName = booking.PassengerName,
                    BookingReference = booking.BookingReference,
                    Pnr = booking.Pnr,
                    TicketNo = booking.SrdvTicketNo,
                    OperatorName = bus.OperatorName,
                    BusType = bus.BusType,
                    Origin = srdvBusService.MapCityCodeToName(bus.FromCity),
                    Destination = srdvBusService.MapCityCodeToName(bus.ToCity),
                    DepartureTime = bus.DepartureTime,
                    BoardingPointTime = booking.BoardingPointTime ?? bus.DepartureTime,
                    ArrivalPointTime = booking.DroppingPointTime ?? bus.ArrivalTime,
                    IsOvernightArrival = bus.ArrivalTime.Date > bus.DepartureTime.Date,
                    BoardingPoint = !string.IsNullOrWhiteSpace(booking.BoardingPointName) ? booking.BoardingPointName : bus.BoardingPoint,
                    ArrivalPoint = !string.IsNullOrWhiteSpace(booking.DroppingPointName) ? booking.DroppingPointName : (!string.IsNullOrWhiteSpace(bus.DroppingPoint) ? bus.DroppingPoint : bus.ToCity),
                    BookedAtUtc = booking.BookedAtUtc,
                    CancelledAtUtc = booking.CancelledAtUtc ?? DateTime.UtcNow,

                    Price = booking.TotalPriceInr,
                    BaseFare = booking.BaseFareInr,
                    Currency = "INR",
                    TotalFareBeforeDiscount = booking.TotalPriceInr + booking.DiscountAmountInr,
                    CancellationPoliciesJson = bus?.CancellationPoliciesJson ?? booking.CancellationPolicyJson,

                    NetFare = booking.NetFareInr,
                    GstPercent = booking.GstPercent,
                    GstAmount = booking.GstAmountInr,

                    AppliedPromotionCode = booking.AppliedPromotionCode,
                    AppliedPromotionType = booking.AppliedPromotionType,
                    DiscountSource = booking.DiscountSource,
                    DiscountAmount = booking.DiscountAmountInr > 0 ? booking.DiscountAmountInr : null,

                    Passengers = passengers.Select(p => new BusPassengerSeatDto
                    {
                        FullName = p.FullName,
                        SeatNumber = p.SeatNumber,
                        Gender = p.Gender
                    }).ToList()
                };

                var pdfBytes = ticketPdfService.GenerateBusTicketPdf(emailReq, isCancelled: booking.Status == "Cancelled", refundAmount: booking.RefundAmountInr ?? 0m);
                var filename = $"bus-voucher-{(string.IsNullOrWhiteSpace(booking.BookingReference) ? booking.Id.ToString() : booking.BookingReference)}.pdf";
                return File(pdfBytes, "application/pdf", filename);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to generate voucher PDF: " + ex.Message });
            }
        }

        [HttpPost("bookings/{id}/resend-confirmation-email")]
        public async Task<IActionResult> ResendConfirmationEmail(string id, [FromQuery] string? email = null)
        {
            int? parsedId = int.TryParse(id, out int bid) ? bid : null;
            var booking = await dbContext.BusReservations
                .AsNoTracking()
                .Include(x => x.BusBooking)
                .FirstOrDefaultAsync(x => (parsedId.HasValue && x.Id == parsedId.Value || x.BookingReference == id || x.Pnr == id));

            if (booking is null)
            {
                return NotFound(new { message = "Bus booking not found." });
            }

            var bus = booking.BusBooking ?? new BusBooking
            {
                FromCity = "Unknown",
                ToCity = "Unknown",
                OperatorName = "Bus Operator",
                BusType = "Bus",
                DepartureTime = booking.BookedAtUtc,
                ArrivalTime = booking.BookedAtUtc.AddHours(4),
                BusNumber = "N/A"
            };

            try
            {
                var passengers = await dbContext.BusReservationPassengers
                    .AsNoTracking()
                    .Where(x => x.BusReservationId == booking.Id)
                    .OrderBy(x => x.Id)
                    .ToListAsync();

                var targetEmail = !string.IsNullOrWhiteSpace(email) ? email.Trim() : (booking.PassengerEmail ?? "");
                if (string.IsNullOrWhiteSpace(targetEmail))
                {
                    return BadRequest(new { message = "Passenger email is not available to dispatch ticket." });
                }

                var emailReq = new SendBusTicketEmailRequest
                {
                    ToEmail = targetEmail,
                    PassengerName = booking.PassengerName,
                    BookingReference = booking.BookingReference,
                    Pnr = booking.Pnr,
                    TicketNo = booking.SrdvTicketNo,
                    OperatorName = bus.OperatorName,
                    BusType = bus.BusType,
                    Origin = srdvBusService.MapCityCodeToName(bus.FromCity),
                    Destination = srdvBusService.MapCityCodeToName(bus.ToCity),
                    DepartureTime = bus.DepartureTime,
                    BoardingPointTime = booking.BoardingPointTime ?? bus.DepartureTime,
                    ArrivalPointTime = booking.DroppingPointTime ?? bus.ArrivalTime,
                    IsOvernightArrival = bus.ArrivalTime.Date > bus.DepartureTime.Date,
                    BoardingPoint = !string.IsNullOrWhiteSpace(booking.BoardingPointName) ? booking.BoardingPointName : bus.BoardingPoint,
                    ArrivalPoint = !string.IsNullOrWhiteSpace(booking.DroppingPointName) ? booking.DroppingPointName : (!string.IsNullOrWhiteSpace(bus.DroppingPoint) ? bus.DroppingPoint : bus.ToCity),
                    BookedAtUtc = booking.BookedAtUtc,
                    CancelledAtUtc = booking.CancelledAtUtc ?? DateTime.UtcNow,

                    Price = booking.TotalPriceInr,
                    BaseFare = booking.BaseFareInr,
                    Currency = "INR",
                    TotalFareBeforeDiscount = booking.TotalPriceInr + booking.DiscountAmountInr,
                    CancellationPoliciesJson = bus?.CancellationPoliciesJson ?? booking.CancellationPolicyJson,

                    NetFare = booking.NetFareInr,
                    GstPercent = booking.GstPercent,
                    GstAmount = booking.GstAmountInr,

                    AppliedPromotionCode = booking.AppliedPromotionCode,
                    AppliedPromotionType = booking.AppliedPromotionType,
                    DiscountSource = booking.DiscountSource,
                    DiscountAmount = booking.DiscountAmountInr > 0 ? booking.DiscountAmountInr : null,

                    Passengers = passengers.Select(p => new BusPassengerSeatDto
                    {
                        FullName = p.FullName,
                        SeatNumber = p.SeatNumber,
                        Gender = p.Gender
                    }).ToList()
                };

                await ticketEmailService.SendBusTicketAsync(emailReq);
                return Ok(new { success = true, message = $"Bus ticket confirmation sent successfully to {targetEmail}." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to send bus ticket email: " + ex.Message });
            }
        }
    }
}


