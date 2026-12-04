using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public class TravelAssistantToolExecutionResult
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string Vertical { get; set; } = "general";
    public string ResultType { get; set; } = "none";
    public int SupplierLatencyMs { get; set; }
    public object Data { get; set; } = System.Array.Empty<object>();
    public List<TravelAssistantStructuredCardDto> Cards { get; set; } = new();
    public List<TravelAssistantActionDto> Actions { get; set; } = new();
    public List<string> QuickReplies { get; set; } = new();
    public string SummaryForModel { get; set; } = string.Empty;
    public object? StructuredPayloadForModel { get; set; }

    public static TravelAssistantToolExecutionResult Fail(string errorCode, string message, string vertical = "general") => new()
    {
        Success = false,
        ErrorCode = errorCode,
        Vertical = vertical,
        ResultType = "error",
        SummaryForModel = message
    };
}

public interface ITravelAssistantTool
{
    string Name { get; }
    string Description { get; }
    bool IsReadOnly { get; }
    Schema ParametersSchema { get; }

    Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default);
}
