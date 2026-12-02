using System;
using System.Collections.Generic;
using PickNBook.Api.Models.DTOs;

namespace PickNBook.Api.Services.Interfaces;

public interface IChatbotKnowledgeProvider
{
    string BuildSystemInstruction(DateOnly todayIst, ChatbotPageContext? context);

    string? SanitizeInternalPath(string? rawPath);

    ChatbotActionDto? BuildSearchAction(
        string? vertical,
        string? from,
        string? to,
        string? departureDate,
        string? returnDate,
        int? adults,
        int? children,
        int? rooms,
        string? tripType,
        DateOnly todayIst);

    ChatbotResponse BuildFallbackResponse(string userMessage, DateOnly todayIst, ChatbotPageContext? context);

    IReadOnlyList<string> GetStarterPrompts();
}
