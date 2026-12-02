using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PickNBook.Api.Models.DTOs;

public class ChatbotRequest
{
    public string Message { get; set; } = string.Empty;
    public List<ChatbotHistoryTurn>? History { get; set; }
    public ChatbotPageContext? Context { get; set; }
}

public class ChatbotHistoryTurn
{
    public string Role { get; set; } = "user";
    public string Text { get; set; } = string.Empty;
}

public class ChatbotPageContext
{
    public string? CurrentPath { get; set; }
    public string? ActiveVertical { get; set; }
}

public class ChatbotActionDto
{
    public string Type { get; set; } = "navigate";
    public string Label { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
}

public class ChatbotSupportPrefillDto
{
    public string Subject { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public class ChatbotResponse
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string Reply { get; set; } = string.Empty;
    public string Intent { get; set; } = "policy_faq";
    public string Vertical { get; set; } = "general";
    public List<ChatbotActionDto> Actions { get; set; } = new();
    public List<string> QuickReplies { get; set; } = new();
    public ChatbotSupportPrefillDto? SupportPrefill { get; set; }
    public string? Disclaimer { get; set; }

    [JsonIgnore]
    public int HttpStatusCode { get; set; } = 200;
}

public class ChatbotPublicConfigResponse
{
    public bool Enabled { get; set; }
    public bool AiConfigured { get; set; }
    public int MaxMessageLength { get; set; }
    public List<string> StarterPrompts { get; set; } = new();
}
