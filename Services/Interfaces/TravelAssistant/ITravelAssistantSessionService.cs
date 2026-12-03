using System.Threading;
using System.Threading.Tasks;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public interface ITravelAssistantSessionService
{
    Task<TravelAssistantSessionDto> CreateSessionAsync(
        string ownerKey,
        int? userId,
        string? guestSessionId,
        string? language = null,
        CancellationToken cancellationToken = default);

    Task<TravelAssistantSessionDto?> GetSessionAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default);

    Task<(TravelAssistantSessionDto? Session, bool OwnershipDenied)> ResolveSessionAsync(
        string? conversationId,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        string? language = null,
        CancellationToken cancellationToken = default);

    Task UpdateSessionAsync(
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default);

    Task AddMessageAsync(
        string conversationId,
        string ownerKey,
        TravelAssistantMessageDto message,
        CancellationToken cancellationToken = default);

    Task<TravelAssistantTravelContextDto> GetTravelContextAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default);

    Task UpdateTravelContextAsync(
        string conversationId,
        string ownerKey,
        TravelAssistantTravelContextDto travelContext,
        CancellationToken cancellationToken = default);

    Task<bool> ClearSessionAsync(
        string conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default);
}
