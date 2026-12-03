using System;
using System.Threading;
using System.Threading.Tasks;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public class TravelAssistantAnalyticsRecord
{
    public string EventType { get; set; } = string.Empty;
    public string? Vertical { get; set; }
    public string? ConversationId { get; set; }
    public string? Language { get; set; }
    public int? GeminiLatencyMs { get; set; }
    public int? SupplierLatencyMs { get; set; }
    public int? SessionDurationSeconds { get; set; }
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string? SafeMetadataJson { get; set; }
}

public interface ITravelAssistantAnalyticsService
{
    Task TrackEventAsync(TravelAssistantAnalyticsRecord record, CancellationToken cancellationToken = default);
}

public class SpeechTranscriptionResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string Transcript { get; set; } = string.Empty;
    public string? DetectedLanguage { get; set; }
}

public class SpeechSynthesisResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? AudioBase64 { get; set; }
    public string? AudioMimeType { get; set; }
}

public interface ITravelAssistantSpeechProvider
{
    bool IsConfigured { get; }

    Task<SpeechTranscriptionResult> TranscribeAsync(
        byte[] audioBytes,
        string mimeType,
        string? languageHint = null,
        CancellationToken cancellationToken = default);

    Task<SpeechSynthesisResult> SynthesizeAsync(
        string text,
        string? languageCode = null,
        CancellationToken cancellationToken = default);
}
