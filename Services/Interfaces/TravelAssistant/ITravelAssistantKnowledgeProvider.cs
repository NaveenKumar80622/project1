using System;
using System.Collections.Generic;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public class TravelAssistantFaqItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public List<string> Keywords { get; set; } = new();
}

public interface ITravelAssistantKnowledgeProvider
{
    string BuildSystemInstruction(
        DateOnly todayIst,
        TravelAssistantSessionDto session,
        string? currentPath,
        string? activeVerticalHint,
        bool isVoiceInput = false);

    IReadOnlyList<string> GetStarterPrompts(string? language = null);

    string? SanitizeInternalPath(string? rawPath);

    bool IsSafeExternalMapUrl(string? rawUrl);

    IReadOnlyList<TravelAssistantFaqItemDto> SearchFaqs(string query, string? vertical = null, int maxResults = 3);

    string GetPolicySummary(string? vertical = null);
}
