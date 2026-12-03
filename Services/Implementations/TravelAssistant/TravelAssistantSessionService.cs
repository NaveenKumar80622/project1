using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Data;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Models.Entities.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Manages persistent conversation state and isolated travel context per customer/guest session.
/// Combines fast IMemoryCache, optional IDistributedCache (e.g. Redis when configured), and EF Core MySQL persistence.
/// </summary>
public class TravelAssistantSessionService : ITravelAssistantSessionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AppDbContext _dbContext;
    private readonly IMemoryCache _memoryCache;
    private readonly IDistributedCache? _distributedCache;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantSessionService> _logger;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> SessionLocks = new(StringComparer.Ordinal);

    public TravelAssistantSessionService(
        AppDbContext dbContext,
        IMemoryCache memoryCache,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantSessionService> logger,
        IDistributedCache? distributedCache = null)
    {
        _dbContext = dbContext;
        _memoryCache = memoryCache;
        _distributedCache = distributedCache;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<TravelAssistantSessionDto> CreateSessionAsync(
        string ownerKey,
        int? userId,
        string? guestSessionId,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var expiry = now.AddMinutes(Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440));
        var sessionId = $"tas_{Guid.NewGuid():N}";
        var conversationId = $"tac_{Guid.NewGuid():N}";
        var lang = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim().ToLowerInvariant();

        var sessionEntity = new TravelAssistantSession
        {
            Id = sessionId,
            OwnerKey = ownerKey,
            UserId = userId,
            GuestSessionId = guestSessionId,
            ActiveVertical = "general",
            PreferredLanguage = lang,
            TravelContextJson = JsonSerializer.Serialize(new TravelAssistantTravelContextDto(), JsonOptions),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ExpiresAtUtc = expiry
        };

        var convEntity = new TravelAssistantConversation
        {
            Id = conversationId,
            SessionId = sessionId,
            OwnerKey = ownerKey,
            LastIntent = "general",
            LastVertical = "general",
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ExpiresAtUtc = expiry
        };

        _dbContext.TravelAssistantSessions.Add(sessionEntity);
        _dbContext.TravelAssistantConversations.Add(convEntity);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var dto = MapToDto(sessionEntity, convEntity, new List<TravelAssistantMessage>());
        await CacheSessionAsync(dto, cancellationToken);
        return dto;
    }

    public async Task<TravelAssistantSessionDto?> GetSessionAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;

        var cacheKey = GetCacheKey(conversationId);
        if (_memoryCache.TryGetValue(cacheKey, out TravelAssistantSessionDto? cached) && cached != null)
        {
            if (cached.ExpiresAtUtc <= DateTime.UtcNow)
            {
                _memoryCache.Remove(cacheKey);
                return null;
            }
            if (!string.Equals(cached.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                return null;
            }
            return CloneSession(cached);
        }

        if (_distributedCache != null)
        {
            try
            {
                var raw = await _distributedCache.GetStringAsync(cacheKey, cancellationToken);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var distDto = JsonSerializer.Deserialize<TravelAssistantSessionDto>(raw, JsonOptions);
                    if (distDto != null && distDto.ExpiresAtUtc > DateTime.UtcNow)
                    {
                        if (!string.Equals(distDto.OwnerKey, ownerKey, StringComparison.Ordinal))
                        {
                            return null;
                        }
                        _memoryCache.Set(cacheKey, CloneSession(distDto), TimeSpan.FromMinutes(Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440)));
                        return distDto;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Distributed cache read skipped for {ConversationId}.", conversationId);
            }
        }

        var conv = await _dbContext.TravelAssistantConversations
            .Include(c => c.Session)
            .Include(c => c.Messages.OrderByDescending(m => m.CreatedAtUtc).Take(Math.Clamp(_settings.MaxConversationHistory, 4, 50)))
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);

        if (conv == null || conv.Session == null || conv.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return null;
        }

        if (!string.Equals(conv.OwnerKey, ownerKey, StringComparison.Ordinal) ||
            !string.Equals(conv.Session.OwnerKey, ownerKey, StringComparison.Ordinal))
        {
            return null;
        }

        var orderedMessages = conv.Messages.OrderBy(m => m.CreatedAtUtc).ToList();
        var dto = MapToDto(conv.Session, conv, orderedMessages);
        await CacheSessionAsync(dto, cancellationToken);
        return dto;
    }

    public async Task<(TravelAssistantSessionDto? Session, bool OwnershipDenied)> ResolveSessionAsync(
        string? conversationId,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            var created = await CreateSessionAsync(ownerKey, userId, guestSessionId, language, cancellationToken);
            return (created, false);
        }

        // Check caches cleanly before falling back to DB
        var cacheKey = GetCacheKey(conversationId);
        if (_memoryCache.TryGetValue(cacheKey, out TravelAssistantSessionDto? cached) && cached != null)
        {
            if (!string.Equals(cached.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                return (null, true);
            }
            if (cached.ExpiresAtUtc > DateTime.UtcNow)
            {
                return (CloneSession(cached), false);
            }
            _memoryCache.Remove(cacheKey);
        }

        if (_distributedCache != null)
        {
            try
            {
                var raw = await _distributedCache.GetStringAsync(cacheKey, cancellationToken);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var distDto = JsonSerializer.Deserialize<TravelAssistantSessionDto>(raw, JsonOptions);
                    if (distDto != null)
                    {
                        if (!string.Equals(distDto.OwnerKey, ownerKey, StringComparison.Ordinal))
                        {
                            return (null, true);
                        }
                        if (distDto.ExpiresAtUtc > DateTime.UtcNow)
                        {
                            _memoryCache.Set(cacheKey, CloneSession(distDto), TimeSpan.FromMinutes(Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440)));
                            return (distDto, false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Distributed cache resolve skipped for {ConversationId}.", conversationId);
            }
        }

        var existingConv = await _dbContext.TravelAssistantConversations
            .Include(c => c.Session)
            .Include(c => c.Messages.OrderByDescending(m => m.CreatedAtUtc).Take(Math.Clamp(_settings.MaxConversationHistory, 4, 50)))
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);

        if (existingConv != null)
        {
            if (!string.Equals(existingConv.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                return (null, true);
            }

            if (existingConv.ExpiresAtUtc > DateTime.UtcNow && existingConv.Session != null)
            {
                var ordered = existingConv.Messages.OrderBy(m => m.CreatedAtUtc).ToList();
                var dto = MapToDto(existingConv.Session, existingConv, ordered);
                await CacheSessionAsync(dto, cancellationToken);
                return (dto, false);
            }
        }

        var fresh = await CreateSessionAsync(ownerKey, userId, guestSessionId, language, cancellationToken);
        return (fresh, false);
    }

    public async Task UpdateSessionAsync(
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var sem = SessionLocks.GetOrAdd(session.ConversationId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(cancellationToken);
        try
        {
            var now = DateTime.UtcNow;
            var expiry = now.AddMinutes(Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440));
            session.UpdatedAtUtc = now;
            session.ExpiresAtUtc = expiry;

            var sessionEntity = await _dbContext.TravelAssistantSessions
                .FirstOrDefaultAsync(s => s.Id == session.SessionId && s.OwnerKey == session.OwnerKey, cancellationToken);

            if (sessionEntity != null)
            {
                sessionEntity.ActiveVertical = session.ActiveVertical;
                sessionEntity.Origin = session.Origin;
                sessionEntity.Destination = session.Destination;
                sessionEntity.TravelDate = session.TravelDate;
                sessionEntity.ReturnDate = session.ReturnDate;
                sessionEntity.Adults = session.Adults;
                sessionEntity.Children = session.Children;
                sessionEntity.Infants = session.Infants;
                sessionEntity.Rooms = session.Rooms;
                sessionEntity.PreferredBudget = session.PreferredBudget;
                sessionEntity.PreferredTravelType = session.PreferredTravelType;
                sessionEntity.PreferredLanguage = session.PreferredLanguage;
                sessionEntity.SelectedResultRef = session.SelectedResultRef;
                sessionEntity.TravelContextJson = JsonSerializer.Serialize(session.TravelContext, JsonOptions);
                sessionEntity.UpdatedAtUtc = now;
                sessionEntity.ExpiresAtUtc = expiry;
            }

            var convEntity = await _dbContext.TravelAssistantConversations
                .FirstOrDefaultAsync(c => c.Id == session.ConversationId && c.OwnerKey == session.OwnerKey, cancellationToken);

            if (convEntity != null)
            {
                convEntity.LastVertical = session.ActiveVertical;
                convEntity.UpdatedAtUtc = now;
                convEntity.ExpiresAtUtc = expiry;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            var cacheKey = GetCacheKey(session.ConversationId);
            if (_memoryCache.TryGetValue(cacheKey, out TravelAssistantSessionDto? existingCached) &&
                existingCached != null &&
                string.Equals(existingCached.OwnerKey, session.OwnerKey, StringComparison.Ordinal) &&
                existingCached.Messages.Count > session.Messages.Count)
            {
                session.Messages = CloneSession(existingCached).Messages;
            }

            await CacheSessionAsync(session, cancellationToken);
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task AddMessageAsync(
        string conversationId,
        string ownerKey,
        TravelAssistantMessageDto message,
        CancellationToken cancellationToken = default)
    {
        var sem = SessionLocks.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(cancellationToken);
        try
        {
            var conv = await _dbContext.TravelAssistantConversations
                .FirstOrDefaultAsync(c => c.Id == conversationId && c.OwnerKey == ownerKey, cancellationToken);

            if (conv == null) return;

            var entity = new TravelAssistantMessage
            {
                ConversationId = conversationId,
                Role = string.IsNullOrWhiteSpace(message.Role) ? "user" : message.Role.Trim(),
                Content = message.Content ?? string.Empty,
                Intent = message.Intent,
                Vertical = message.Vertical,
                Language = message.Language,
                CreatedAtUtc = message.CreatedAtUtc == default ? DateTime.UtcNow : message.CreatedAtUtc
            };

            _dbContext.TravelAssistantMessages.Add(entity);
            conv.UpdatedAtUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(message.Intent)) conv.LastIntent = message.Intent;
            if (!string.IsNullOrWhiteSpace(message.Vertical)) conv.LastVertical = message.Vertical;

            await _dbContext.SaveChangesAsync(cancellationToken);

            var cacheKey = GetCacheKey(conversationId);
            if (_memoryCache.TryGetValue(cacheKey, out TravelAssistantSessionDto? cached) &&
                cached != null &&
                string.Equals(cached.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                var cloned = CloneSession(cached);
                cloned.Messages.Add(message);
                var maxHist = Math.Clamp(_settings.MaxConversationHistory, 4, 50);
                if (cloned.Messages.Count > maxHist)
                {
                    cloned.Messages = cloned.Messages.TakeLast(maxHist).ToList();
                }
                await CacheSessionAsync(cloned, cancellationToken);
            }
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<TravelAssistantTravelContextDto> GetTravelContextAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionAsync(conversationId, ownerKey, cancellationToken);
        return session?.TravelContext ?? new TravelAssistantTravelContextDto();
    }

    public async Task UpdateTravelContextAsync(
        string conversationId,
        string ownerKey,
        TravelAssistantTravelContextDto travelContext,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionAsync(conversationId, ownerKey, cancellationToken);
        if (session == null) return;
        session.TravelContext = travelContext;
        await UpdateSessionAsync(session, cancellationToken);
    }

    public async Task<bool> ClearSessionAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default)
    {
        var conv = await _dbContext.TravelAssistantConversations
            .Include(c => c.Session)
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);

        if (conv == null || !string.Equals(conv.OwnerKey, ownerKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (conv.Session != null)
        {
            _dbContext.TravelAssistantSessions.Remove(conv.Session);
        }
        _dbContext.TravelAssistantConversations.Remove(conv);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var cacheKey = GetCacheKey(conversationId);
        _memoryCache.Remove(cacheKey);
        if (_distributedCache != null)
        {
            try { await _distributedCache.RemoveAsync(cacheKey, cancellationToken); } catch { /* ignore */ }
        }
        return true;
    }

    private async Task CacheSessionAsync(TravelAssistantSessionDto dto, CancellationToken cancellationToken)
    {
        var cacheKey = GetCacheKey(dto.ConversationId);
        var ttl = TimeSpan.FromMinutes(Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440));
        var serialized = JsonSerializer.Serialize(dto, JsonOptions);
        var isolatedCopy = JsonSerializer.Deserialize<TravelAssistantSessionDto>(serialized, JsonOptions) ?? dto;
        _memoryCache.Set(cacheKey, isolatedCopy, ttl);

        if (_distributedCache != null)
        {
            try
            {
                await _distributedCache.SetStringAsync(
                    cacheKey,
                    serialized,
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl },
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Distributed cache write skipped for {ConversationId}. Removing stale key.", dto.ConversationId);
                try { await _distributedCache.RemoveAsync(cacheKey, cancellationToken); } catch { /* ignore */ }
            }
        }
    }

    private static TravelAssistantSessionDto CloneSession(TravelAssistantSessionDto source)
    {
        var json = JsonSerializer.Serialize(source, JsonOptions);
        return JsonSerializer.Deserialize<TravelAssistantSessionDto>(json, JsonOptions) ?? new TravelAssistantSessionDto();
    }

    private static string GetCacheKey(string conversationId) => $"travel_assistant:session:{conversationId}";

    private static TravelAssistantSessionDto MapToDto(
        TravelAssistantSession s,
        TravelAssistantConversation c,
        List<TravelAssistantMessage> messages)
    {
        TravelAssistantTravelContextDto travelCtx;
        try
        {
            travelCtx = string.IsNullOrWhiteSpace(s.TravelContextJson)
                ? new TravelAssistantTravelContextDto()
                : (JsonSerializer.Deserialize<TravelAssistantTravelContextDto>(s.TravelContextJson, JsonOptions)
                   ?? new TravelAssistantTravelContextDto());
        }
        catch
        {
            travelCtx = new TravelAssistantTravelContextDto();
        }

        return new TravelAssistantSessionDto
        {
            SessionId = s.Id,
            ConversationId = c.Id,
            OwnerKey = s.OwnerKey,
            UserId = s.UserId,
            GuestSessionId = s.GuestSessionId,
            ActiveVertical = s.ActiveVertical,
            Origin = s.Origin,
            Destination = s.Destination,
            TravelDate = s.TravelDate,
            ReturnDate = s.ReturnDate,
            Adults = s.Adults,
            Children = s.Children,
            Infants = s.Infants,
            Rooms = s.Rooms,
            PreferredBudget = s.PreferredBudget,
            PreferredTravelType = s.PreferredTravelType,
            PreferredLanguage = s.PreferredLanguage,
            SelectedResultRef = s.SelectedResultRef,
            CreatedAtUtc = s.CreatedAtUtc,
            UpdatedAtUtc = s.UpdatedAtUtc,
            ExpiresAtUtc = c.ExpiresAtUtc,
            TravelContext = travelCtx,
            Messages = messages.Select(m => new TravelAssistantMessageDto
            {
                Role = m.Role,
                Content = m.Content,
                Intent = m.Intent,
                Vertical = m.Vertical,
                Language = m.Language,
                CreatedAtUtc = m.CreatedAtUtc
            }).ToList()
        };
    }
}
