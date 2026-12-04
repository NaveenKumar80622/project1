namespace PickNBook.Api.Models.Config;

/// <summary>
/// Configuration settings for the isolated V2 AI Conversational Travel Discovery Assistant.
/// Disabled by default until explicitly verified and enabled in staging/production.
/// </summary>
public class TravelAssistantSettings
{
    public const string SectionName = "TravelAssistant";

    public bool Enabled { get; set; } = false;
    public string Provider { get; set; } = "Gemini";
    public string EndpointBaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = "gemini-3.5-flash-lite";
    public string FallbackModel { get; set; } = "gemini-flash-lite-latest";
    public string SecondaryFallbackModel { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;

    public int ConversationExpiryMinutes { get; set; } = 60;
    public int ExpiredSessionRetentionHours { get; set; } = 24;
    public int AnalyticsRetentionDays { get; set; } = 90;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public int MaxFunctionCallsPerTurn { get; set; } = 5;
    public int MaxGeminiRequestsPerTurn { get; set; } = 6;
    public int MaxConversationHistory { get; set; } = 20;
    public int MaxMessageLength { get; set; } = 1000;
    public int RequestTimeoutSeconds { get; set; } = 35;
    public int SupplierTimeoutSeconds { get; set; } = 20;
    public int MaxOutputTokens { get; set; } = 2048;
    public double Temperature { get; set; } = 0.25;
    public int ThinkingBudget { get; set; } = 512;
    public int RateLimitPerMinute { get; set; } = 20;
    public int MaxSearchResultsReturned { get; set; } = 15;
    public string GuestTokenSecret { get; set; } = string.Empty;

    // Optional Phase 5 Voice capabilities (disabled unless configured)
    public bool EnableVoice { get; set; } = false;
    public string SpeechProvider { get; set; } = string.Empty;
    public string SpeechApiKey { get; set; } = string.Empty;
    public string SpeechRegion { get; set; } = string.Empty;
    public string GooglePlacesApiKey { get; set; } = string.Empty;
}
