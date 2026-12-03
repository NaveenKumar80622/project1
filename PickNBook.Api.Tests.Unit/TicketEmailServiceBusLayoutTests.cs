using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using PickNBook.Api.Data;
using PickNBook.Api.Models;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services;

namespace PickNBook.Api.Tests.Unit;

public class TicketEmailServiceBusLayoutTests
{
    private sealed class CapturingEmailService : IEmailService
    {
        public string? LastToEmail { get; private set; }
        public string? LastSubject { get; private set; }
        public string? LastBody { get; private set; }
        public List<EmailAttachment> LastAttachments { get; private set; } = new();

        public Task SendEmailAsync(string toEmail, string subject, string body, string? replyToEmail = null)
            => SendEmailWithAttachmentsAsync(toEmail, subject, body, Array.Empty<EmailAttachment>(), replyToEmail);

        public Task SendEmailWithAttachmentsAsync(
            string toEmail,
            string subject,
            string body,
            IEnumerable<EmailAttachment> attachments,
            string? replyToEmail = null)
        {
            LastToEmail = toEmail;
            LastSubject = subject;
            LastBody = body;
            LastAttachments = attachments.ToList();
            return Task.CompletedTask;
        }
    }

    private sealed class StubPdfService : ITicketPdfService
    {
        public List<(string FileName, byte[] Content)> GenerateFlightTicketPdf(SendFlightTicketEmailRequest request, bool isCancelled = false, decimal refundAmount = 0m)
            => new();

        public byte[] GenerateBusTicketPdf(SendBusTicketEmailRequest request, bool isCancelled = false, decimal refundAmount = 0m)
            => new byte[] { 0x25, 0x50, 0x44, 0x46 };

        public byte[] GenerateHotelTicketPdf(HotelReservation reservation)
            => new byte[] { 0x25, 0x50, 0x44, 0x46 };
    }

    private static TicketEmailService CreateService(CapturingEmailService emailSpy)
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().Options;
        return new TicketEmailService(emailSpy, new StubPdfService(), new AppDbContext(dbOptions));
    }

    private static SendBusTicketEmailRequest CreateSampleBusRequest() => new()
    {
        ToEmail = "passenger@example.com",
        PassengerName = "Test User",
        BookingReference = "BS-20261201083829-222",
        Pnr = "TS261201140732547710SVYS/887099/vasavi 143",
        TicketNo = "DB9DPJKN",
        OperatorName = "Vasavi travels",
        BusType = "Non A/C Seater / Sleeper (2+1)",
        Origin = "Proddatur",
        Destination = "Hyderabad",
        DepartureTime = new DateTime(2026, 12, 1, 21, 50, 0),
        ArrivalTime = new DateTime(2026, 12, 2, 5, 42, 0),
        BoardingPoint = "produtur",
        BoardingPointTime = new DateTime(2026, 12, 1, 21, 50, 0),
        ArrivalPoint = "Ameerpet",
        ArrivalPointTime = new DateTime(2026, 12, 2, 5, 42, 0),
        BookedAtUtc = new DateTime(2026, 12, 1, 8, 38, 0, DateTimeKind.Utc),
        Price = 840.00m,
        BaseFare = 800.00m,
        GstAmount = 40.00m,
        TotalFareBeforeDiscount = 840.00m,
        SeatNumber = "L3",
        Passengers = new List<BusPassengerSeatDto>
        {
            new() { FullName = "Test User", Gender = "Male", SeatNumber = "L3" }
        }
    };

    private static string ExtractJourneySection(string html)
    {
        var match = Regex.Match(
            html,
            @"<!-- 3\. JOURNEY ROUTE & TIMELINE -->(?<section>.*?)<!-- 4\.",
            RegexOptions.Singleline);
        Assert.True(match.Success, "Could not locate Section 3 (JOURNEY ROUTE & TIMELINE) in generated HTML.");
        return match.Groups["section"].Value;
    }

    [Fact]
    public async Task SendBusTicketAsync_KeepsDepartureAndArrivalSideBySideWithRightAlignedArrival()
    {
        var spy = new CapturingEmailService();
        var sut = CreateService(spy);
        var req = CreateSampleBusRequest();

        await sut.SendBusTicketAsync(req);

        Assert.NotNull(spy.LastBody);
        var html = spy.LastBody!;

        Assert.DoesNotContain("route-arrow", html, StringComparison.Ordinal);
        Assert.DoesNotContain("rotate(90deg)", html, StringComparison.Ordinal);

        var journeySection = ExtractJourneySection(html);
        Assert.DoesNotContain("stack-col", journeySection, StringComparison.Ordinal);
        Assert.Contains("table-layout: fixed;", journeySection, StringComparison.Ordinal);
        Assert.Contains("DEPARTURE", journeySection, StringComparison.Ordinal);
        Assert.Contains("ARRIVAL", journeySection, StringComparison.Ordinal);
        Assert.Contains("text-align: right;", journeySection, StringComparison.Ordinal);

        // Ensure downstream multi-column detail sections retain mobile stacking
        Assert.Contains("class=\"stack-col stack-col-border\"", html, StringComparison.Ordinal);

        // Verify inline logo + PDF attachments
        Assert.Contains(spy.LastAttachments, a => a.FileName == "bus-ticket-BS-20261201083829-222.pdf" && !a.IsInline);
        Assert.Contains(spy.LastAttachments, a => a.ContentId == "picknbook-logo" && a.IsInline);
    }

    [Fact]
    public async Task SendBusCancellationAsync_KeepsDepartureAndArrivalSideBySideWithFallbacks()
    {
        var spy = new CapturingEmailService();
        var sut = CreateService(spy);
        var req = CreateSampleBusRequest();
        req.BoardingPoint = string.Empty;
        req.ArrivalPoint = "   ";

        await sut.SendBusCancellationAsync(req, 650.00m);

        Assert.NotNull(spy.LastBody);
        var html = spy.LastBody!;

        Assert.DoesNotContain("route-arrow", html, StringComparison.Ordinal);
        Assert.DoesNotContain("rotate(90deg)", html, StringComparison.Ordinal);

        var journeySection = ExtractJourneySection(html);
        Assert.DoesNotContain("stack-col", journeySection, StringComparison.Ordinal);
        Assert.Contains("text-align: right;", journeySection, StringComparison.Ordinal);
        Assert.Contains("Boarding Point:</b><br/>-", journeySection, StringComparison.Ordinal);
        Assert.Contains("Dropping Point:</b><br/>-", journeySection, StringComparison.Ordinal);
        Assert.Contains("Cancellation Confirmation:", journeySection, StringComparison.Ordinal);

        Assert.Contains(spy.LastAttachments, a => a.FileName == "bus-cancelled-BS-20261201083829-222.pdf" && !a.IsInline);
        Assert.Contains(spy.LastAttachments, a => a.ContentId == "picknbook-logo" && a.IsInline);
    }
}
