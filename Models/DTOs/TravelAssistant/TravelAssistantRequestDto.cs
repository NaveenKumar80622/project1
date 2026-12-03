using System.ComponentModel.DataAnnotations;

namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelAssistantRequestDto
{
    [Required]
    [MaxLength(1500)]
    public string Message { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? ConversationId { get; set; }

    [MaxLength(16)]
    public string? Language { get; set; }

    [MaxLength(32)]
    public string? ActiveVertical { get; set; }

    [MaxLength(256)]
    public string? CurrentPath { get; set; }

    [MaxLength(100)]
    public string? SelectedResultRef { get; set; }

    public TravelSearchFilterDto? Filters { get; set; }

    public bool IsVoiceInput { get; set; } = false;
}

public class TravelAssistantPublicConfigDto
{
    public bool Enabled { get; set; }
    public bool AiConfigured { get; set; }
    public bool VoiceEnabled { get; set; }
    public int MaxMessageLength { get; set; }
    public int ConversationExpiryMinutes { get; set; }
    public string[] SupportedLanguages { get; set; } = ["en", "hi", "te", "ta", "kn"];
    public string[] StarterPrompts { get; set; } = System.Array.Empty<string>();
}

public class TravelAssistantResetRequestDto
{
    [MaxLength(64)]
    public string? ConversationId { get; set; }
}

public class TravelAssistantAnalyticsClickDto
{
    [MaxLength(64)]
    public string? ConversationId { get; set; }

    [Required]
    [MaxLength(64)]
    public string EventType { get; set; } = "result_click";

    [MaxLength(32)]
    public string? Vertical { get; set; }

    [MaxLength(100)]
    public string? ResultRef { get; set; }

    [MaxLength(256)]
    public string? TargetRoute { get; set; }

    [MaxLength(16)]
    public string? Language { get; set; }
}

public class TravelAssistantVoiceRequestDto
{
    [MaxLength(64)]
    public string? ConversationId { get; set; }

    [MaxLength(16)]
    public string? Language { get; set; }

    /// <summary>Optional pre-transcribed text from Web Speech API or client STT.</summary>
    [MaxLength(1500)]
    public string? Transcript { get; set; }

    /// <summary>Optional base64 audio payload when server speech provider is configured.</summary>
    public string? AudioBase64 { get; set; }

    [MaxLength(64)]
    public string? AudioMimeType { get; set; }

    public bool RequestAudioReply { get; set; } = false;

    [MaxLength(256)]
    public string? CurrentPath { get; set; }

    [MaxLength(32)]
    public string? ActiveVertical { get; set; }
}
