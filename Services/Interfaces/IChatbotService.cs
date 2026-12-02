using System.Threading;
using System.Threading.Tasks;
using PickNBook.Api.Models.DTOs;

namespace PickNBook.Api.Services.Interfaces;

public interface IChatbotService
{
    ChatbotPublicConfigResponse GetPublicConfig();

    Task<ChatbotResponse> SendMessageAsync(ChatbotRequest request, CancellationToken cancellationToken = default);
}
