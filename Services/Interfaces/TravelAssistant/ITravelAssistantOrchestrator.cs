using System.Threading;
using System.Threading.Tasks;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public interface ITravelAssistantOrchestrator
{
    Task<TravelAssistantResponseDto> OrchestrateAsync(
        TravelAssistantRequestDto request,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default);
}
