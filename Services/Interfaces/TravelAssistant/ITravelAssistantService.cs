using System.Threading;
using System.Threading.Tasks;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public interface ITravelAssistantService
{
    TravelAssistantPublicConfigDto GetPublicConfig();

    Task<TravelAssistantResponseDto> SendMessageAsync(
        TravelAssistantRequestDto request,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        CancellationToken cancellationToken = default);

    Task<TravelAssistantVoiceResponseDto> ProcessVoiceAsync(
        TravelAssistantVoiceRequestDto request,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        CancellationToken cancellationToken = default);

    Task<bool> ResetSessionAsync(
        string? conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default);

    Task RecordAnalyticsClickAsync(
        TravelAssistantAnalyticsClickDto request,
        string ownerKey,
        CancellationToken cancellationToken = default);
}
