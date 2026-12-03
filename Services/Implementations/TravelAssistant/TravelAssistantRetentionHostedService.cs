using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Models.Config;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Periodically removes expired Travel Assistant V2 conversations/sessions and aged analytics events.
/// Strictly scoped to travel_assistant_* tables; never deletes active sessions or unrelated tables.
/// </summary>
public class TravelAssistantRetentionHostedService : BackgroundService
{
    private const int BatchSize = 250;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantRetentionHostedService> _logger;

    public TravelAssistantRetentionHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantRetentionHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Clamp(_settings.CleanupIntervalMinutes, 5, 1440));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCleanupOnceAsync(stoppingToken);
        }
    }

    public async Task<(int DeletedConversations, int DeletedSessions, int DeletedAnalytics)> RunCleanupOnceAsync(
        CancellationToken cancellationToken = default)
    {
        int deletedConversations = 0;
        int deletedSessions = 0;
        int deletedAnalytics = 0;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetService<AppDbContext>();
            if (dbContext == null)
            {
                return (0, 0, 0);
            }

            var now = DateTime.UtcNow;
            var retentionGrace = TimeSpan.FromHours(Math.Clamp(_settings.ExpiredSessionRetentionHours, 1, 720));
            var expiredCutoff = now - retentionGrace;
            var analyticsCutoff = now.AddDays(-Math.Clamp(_settings.AnalyticsRetentionDays, 1, 365));

            var expiredConversations = await dbContext.TravelAssistantConversations
                .Where(c => c.ExpiresAtUtc < now && c.ExpiresAtUtc <= expiredCutoff)
                .OrderBy(c => c.ExpiresAtUtc)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            if (expiredConversations.Count > 0)
            {
                var convIds = expiredConversations.Select(c => c.Id).ToList();
                var expiredMessages = await dbContext.TravelAssistantMessages
                    .Where(m => convIds.Contains(m.ConversationId))
                    .ToListAsync(cancellationToken);

                if (expiredMessages.Count > 0)
                {
                    dbContext.TravelAssistantMessages.RemoveRange(expiredMessages);
                }

                dbContext.TravelAssistantConversations.RemoveRange(expiredConversations);
                deletedConversations = await dbContext.SaveChangesAsync(cancellationToken);
            }

            var expiredSessions = await dbContext.TravelAssistantSessions
                .Where(s => s.ExpiresAtUtc < now &&
                            s.ExpiresAtUtc <= expiredCutoff &&
                            !dbContext.TravelAssistantConversations.Any(c => c.SessionId == s.Id))
                .OrderBy(s => s.ExpiresAtUtc)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            if (expiredSessions.Count > 0)
            {
                dbContext.TravelAssistantSessions.RemoveRange(expiredSessions);
                deletedSessions = await dbContext.SaveChangesAsync(cancellationToken);
            }

            var agedAnalytics = await dbContext.TravelAssistantAnalyticsEvents
                .Where(e => e.CreatedAtUtc <= analyticsCutoff)
                .OrderBy(e => e.CreatedAtUtc)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            if (agedAnalytics.Count > 0)
            {
                dbContext.TravelAssistantAnalyticsEvents.RemoveRange(agedAnalytics);
                deletedAnalytics = await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during host shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Travel Assistant retention cleanup cycle skipped.");
        }

        return (deletedConversations, deletedSessions, deletedAnalytics);
    }
}
