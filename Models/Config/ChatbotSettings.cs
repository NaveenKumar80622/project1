namespace PickNBook.Api.Models.Config;

/// <summary>
/// Configuration for the user-side, zero-DB travel chatbot proxy.
/// </summary>
public class ChatbotSettings
{
    public const string SectionName = "Chatbot";

    public bool Enabled { get; set; } = true;
    public string Provider { get; set; } = "Gemini";
    public string EndpointBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public string Model { get; set; } = "gemini-flash-lite-latest";
    public string FallbackModel { get; set; } = "gemini-3.5-flash-lite";
    public string SecondaryFallbackModel { get; set; } = "gemini-3.1-flash-lite";
    public string ApiKey { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 25;
    public int MaxOutputTokens { get; set; } = 1600;
    public double Temperature { get; set; } = 0.55;
    public int ThinkingBudget { get; set; } = 1024;
    public int MaxMessageLength { get; set; } = 500;
    public int MaxHistoryTurns { get; set; } = 8;
    public int RateLimitPerMinute { get; set; } = 12;
}
