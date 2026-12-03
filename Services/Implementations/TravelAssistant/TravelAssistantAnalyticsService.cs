using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PickNBook.Api.Data;
using PickNBook.Api.Models.Entities.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Persists non-PII discovery analytics events for Travel Assistant V2 without altering existing booking analytics.
/// </summary>
public class TravelAssistantAnalyticsService : ITravelAssistantAnalyticsService
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<TravelAssistantAnalyticsService> _logger;

    public TravelAssistantAnalyticsService(
        AppDbContext dbContext,
        ILogger<TravelAssistantAnalyticsService> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task TrackEventAsync(TravelAssistantAnalyticsRecord record, CancellationToken cancellationToken = default)
    {
        if (record == null || string.IsNullOrWhiteSpace(record.EventType)) return;

        var entity = new TravelAssistantAnalyticsEvent
        {
            EventType = Truncate(record.EventType.Trim(), 64)!,
            Vertical = Truncate(record.Vertical, 32),
            ConversationId = Truncate(record.ConversationId, 64),
            Language = Truncate(record.Language, 16),
            GeminiLatencyMs = record.GeminiLatencyMs,
            SupplierLatencyMs = record.SupplierLatencyMs,
            SessionDurationSeconds = record.SessionDurationSeconds,
            Success = record.Success,
            ErrorCode = Truncate(record.ErrorCode, 64),
            MetadataJson = Truncate(record.SafeMetadataJson, 16000),
            CreatedAtUtc = DateTime.UtcNow
        };

        try
        {
            _dbContext.TravelAssistantAnalyticsEvents.Add(entity);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _dbContext.Entry(entity).State = EntityState.Detached;
            _logger.LogWarning(ex, "TravelAssistant analytics recording failed for {EventType}.", record.EventType);
        }
    }

    private static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        return value.Length <= maxLen ? value : value[..maxLen];
    }
}
