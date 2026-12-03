using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public class GeminiTurnRequest
{
    public string SystemInstruction { get; set; } = string.Empty;
    public List<Content> Contents { get; set; } = new();
    public List<FunctionDeclaration> Tools { get; set; } = new();
    public List<string> AllowedFunctionNames { get; set; } = new();
    public bool ForceNoTools { get; set; } = false;
    public int MaxRequestsBudget { get; set; } = 3;
}

public class GeminiFunctionCallRequest
{
    public string? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public JsonElement Arguments { get; set; }
}

public class GeminiTurnResult
{
    public bool Success { get; set; }
    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
    public string? ErrorCode { get; set; }
    public string? ErrorSummary { get; set; }
    public string? ModelUsed { get; set; }
    public int LatencyMs { get; set; }
    public int RequestsExecuted { get; set; }
    public string? Text { get; set; }
    public Content? ModelContent { get; set; }
    public List<GeminiFunctionCallRequest> FunctionCalls { get; set; } = new();
}

public interface IGeminiTravelAssistantClient
{
    bool IsConfigured { get; }

    Task<GeminiTurnResult> GenerateTurnAsync(
        GeminiTurnRequest request,
        CancellationToken cancellationToken = default);
}
