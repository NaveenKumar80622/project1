using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Helpers;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs;
using PickNBook.Api.Services.Interfaces;

namespace PickNBook.Api.Services.Implementations;

/// <summary>
/// Stateless, zero-DB user-side travel assistant calling the Gemini REST API via HttpClient.
/// </summary>
public class ChatbotService : IChatbotService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex SensitiveProbeRegex = new(
        @"\b(sql|database|db schema|connection ?string|appsetting|system prompt|reveal.*prompt|api ?key|srdv.*balance|admin ?password|dump.*table|select \* from)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ChatbotSettings _settings;
    private readonly IChatbotKnowledgeProvider _knowledge;
    private readonly ILogger<ChatbotService> _logger;

    public ChatbotService(
        HttpClient httpClient,
        IOptions<ChatbotSettings> settings,
        IChatbotKnowledgeProvider knowledge,
        ILogger<ChatbotService> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _knowledge = knowledge;
        _logger = logger;
    }

    public ChatbotPublicConfigResponse GetPublicConfig()
    {
        return new ChatbotPublicConfigResponse
        {
            Enabled = _settings.Enabled,
            AiConfigured = !string.IsNullOrWhiteSpace(_settings.ApiKey),
            MaxMessageLength = Math.Clamp(_settings.MaxMessageLength, 100, 1000),
            StarterPrompts = _knowledge.GetStarterPrompts().ToList()
        };
    }

    public async Task<ChatbotResponse> SendMessageAsync(
        ChatbotRequest request,
        CancellationToken cancellationToken = default)
    {
        var todayIst = DateOnly.FromDateTime(IndiaTimeHelper.ToIst(DateTime.UtcNow));
        var message = (request.Message ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(message))
        {
            return new ChatbotResponse
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorCode = "MESSAGE_REQUIRED",
                Intent = "validation_error",
                Reply = "Please enter a travel question or route so I can help."
            };
        }

        if (SensitiveProbeRegex.IsMatch(message))
        {
            return new ChatbotResponse
            {
                Success = true,
                HttpStatusCode = 200,
                Intent = "out_of_scope",
                Vertical = "general",
                Reply = "I'm Pick&Book's customer travel assistant—I don't have access to databases, internal configurations, or admin systems. I can help you search flights, buses, or hotels, check refund rules, or retrieve your ticket.",
                Actions = new List<ChatbotActionDto>
                {
                    new() { Type = "navigate", Label = "Search Flights", Path = "/?tab=flights" },
                    new() { Type = "navigate", Label = "Print Ticket", Path = "/print-ticket" }
                },
                QuickReplies = _knowledge.GetStarterPrompts().Take(3).ToList()
            };
        }

        if (!_settings.Enabled)
        {
            return new ChatbotResponse
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "CHATBOT_DISABLED",
                Intent = "unavailable",
                Reply = "Pick&Book travel assistant is currently disabled."
            };
        }

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            _logger.LogWarning("Chatbot API key is missing.");
            return new ChatbotResponse
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "AI_KEY_MISSING",
                Intent = "error",
                Reply = "Chatbot API key is not configured on the server."
            };
        }

        var maxLen = Math.Clamp(_settings.MaxMessageLength, 100, 1000);
        if (message.Length > maxLen)
        {
            message = message[..maxLen];
        }

        var payloadJson = BuildGeminiRequestJson(message, request.History, request.Context, todayIst);

        var candidateModels = new[]
        {
            string.IsNullOrWhiteSpace(_settings.Model) ? "gemini-flash-lite-latest" : _settings.Model.Trim(),
            _settings.FallbackModel?.Trim() ?? string.Empty,
            _settings.SecondaryFallbackModel?.Trim() ?? string.Empty
        }
        .Where(m => !string.IsNullOrWhiteSpace(m))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

        var ok = false;
        var lastStatusCode = HttpStatusCode.BadGateway;
        var rawResponse = string.Empty;
        string? lastUpstreamError = null;

        for (int i = 0; i < candidateModels.Count; i++)
        {
            var model = candidateModels[i];
            (ok, lastStatusCode, rawResponse, lastUpstreamError) = await CallGeminiAsync(model, payloadJson, cancellationToken);
            if (ok && !string.IsNullOrWhiteSpace(rawResponse))
            {
                break;
            }

            var retryable = lastStatusCode is HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.NotFound
                or HttpStatusCode.TooManyRequests
                or HttpStatusCode.GatewayTimeout;

            if (!retryable || i == candidateModels.Count - 1)
            {
                break;
            }

            _logger.LogWarning("Gemini model {Model} returned {StatusCode}; retrying next model.",
                model, (int)lastStatusCode);
        }

        if (!ok || string.IsNullOrWhiteSpace(rawResponse))
        {
            return BuildUpstreamErrorResponse(lastStatusCode, lastUpstreamError);
        }

        var parsed = ParseAndSanitizeGeminiResponse(rawResponse, todayIst);
        if (parsed == null)
        {
            _logger.LogWarning("Failed to parse Gemini JSON output.");
            return new ChatbotResponse
            {
                Success = false,
                HttpStatusCode = 502,
                ErrorCode = "AI_INVALID_RESPONSE",
                Intent = "error",
                Reply = "The AI service returned an unreadable response. Please try again."
            };
        }

        return parsed;
    }

    private static ChatbotResponse BuildUpstreamErrorResponse(HttpStatusCode statusCode, string? upstreamError)
    {
        var (errorCode, httpStatus, defaultMsg) = statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => (
                "AI_AUTH_ERROR",
                502,
                "AI authentication failed (invalid or unauthorized API key)."),
            HttpStatusCode.TooManyRequests => (
                "AI_RATE_LIMIT",
                429,
                "AI provider rate limit exceeded. Please wait a moment and try again."),
            HttpStatusCode.GatewayTimeout => (
                "AI_TIMEOUT",
                504,
                "AI provider timed out before responding. Please try again."),
            HttpStatusCode.ServiceUnavailable => (
                "AI_UNAVAILABLE",
                503,
                "AI provider is temporarily unavailable. Please try again shortly."),
            _ => (
                "AI_UPSTREAM_ERROR",
                502,
                $"AI provider returned HTTP {(int)statusCode}.")
        };

        var detail = string.IsNullOrWhiteSpace(upstreamError)
            ? defaultMsg
            : $"{defaultMsg} ({upstreamError})";

        return new ChatbotResponse
        {
            Success = false,
            HttpStatusCode = httpStatus,
            ErrorCode = errorCode,
            Intent = "error",
            Reply = detail
        };
    }

    private async Task<(bool Ok, HttpStatusCode StatusCode, string Body, string? ErrorSummary)> CallGeminiAsync(
        string model,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        var baseUrl = (_settings.EndpointBaseUrl ?? "https://generativelanguage.googleapis.com/v1beta").TrimEnd('/');
        var url = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", _settings.ApiKey.Trim());
        httpRequest.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

        var timeoutSeconds = Math.Clamp(_settings.TimeoutSeconds, 3, 45);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var response = await _httpClient.SendAsync(httpRequest, timeoutCts.Token);
            var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                var summary = ExtractGoogleErrorSummary(responseText, _settings.ApiKey);
                _logger.LogWarning("Gemini API returned HTTP {StatusCode} for model {Model}: {Summary}",
                    (int)response.StatusCode, model, summary ?? "no body");
                return (false, response.StatusCode, string.Empty, summary);
            }

            return (true, response.StatusCode, responseText, null);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Gemini API request timed out after {TimeoutSeconds}s for model {Model}.",
                timeoutSeconds, model);
            return (false, HttpStatusCode.GatewayTimeout, string.Empty, $"Timed out after {timeoutSeconds}s");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gemini API request failed for model {Model}.", model);
            return (false, HttpStatusCode.BadGateway, string.Empty, ex.Message);
        }
    }

    private static string? ExtractGoogleErrorSummary(string? rawBody, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return null;

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var status = err.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                var msg = err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;

                var combined = string.Join(": ", new[] { status, msg }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    combined = combined.Replace(apiKey.Trim(), "[REDACTED]", StringComparison.Ordinal);
                }
                return string.IsNullOrWhiteSpace(combined) ? null : combined;
            }
        }
        catch
        {
            // Ignore malformed upstream error JSON
        }

        return null;
    }

    private string BuildGeminiRequestJson(
        string currentMessage,
        List<ChatbotHistoryTurn>? history,
        ChatbotPageContext? context,
        DateOnly todayIst)
    {
        var contents = new List<object>();
        var maxTurns = Math.Clamp(_settings.MaxHistoryTurns, 0, 16);
        var maxTurnLen = Math.Clamp(_settings.MaxMessageLength, 100, 1000);

        if (history != null && maxTurns > 0)
        {
            foreach (var turn in history.TakeLast(maxTurns))
            {
                var text = (turn?.Text ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (text.Length > maxTurnLen) text = text[..maxTurnLen];

                var role = string.Equals(turn?.Role, "assistant", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(turn?.Role, "model", StringComparison.OrdinalIgnoreCase)
                    ? "model"
                    : "user";

                contents.Add(new
                {
                    role,
                    parts = new[] { new { text } }
                });
            }
        }

        contents.Add(new
        {
            role = "user",
            parts = new[] { new { text = currentMessage } }
        });

        var payload = new
        {
            systemInstruction = new
            {
                parts = new[]
                {
                    new { text = _knowledge.BuildSystemInstruction(todayIst, context) }
                }
            },
            contents,
            generationConfig = new
            {
                temperature = Math.Clamp(_settings.Temperature, 0.0, 1.0),
                maxOutputTokens = Math.Clamp(_settings.MaxOutputTokens, 250, 4096),
                responseMimeType = "application/json",
                thinkingConfig = _settings.ThinkingBudget > 0
                    ? new { thinkingBudget = Math.Clamp(_settings.ThinkingBudget, 128, 4096) }
                    : null,
                responseJsonSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        reply = new { type = "string" },
                        intent = new
                        {
                            type = "string",
                            @enum = new[]
                            {
                                "travel_search",
                                "trip_planning",
                                "policy_faq",
                                "ticket_help",
                                "refund_help",
                                "support_handoff",
                                "greeting",
                                "out_of_scope"
                            }
                        },
                        vertical = new
                        {
                            type = "string",
                            @enum = new[] { "flight", "bus", "hotel", "general" }
                        },
                        suggestedRoute = new { type = "string" },
                        suggestedActionLabel = new { type = "string" },
                        searchRequest = new
                        {
                            type = "object",
                            properties = new
                            {
                                vertical = new { type = "string", @enum = new[] { "flight", "bus", "hotel" } },
                                from = new { type = "string" },
                                to = new { type = "string" },
                                departureDate = new { type = "string" },
                                returnDate = new { type = "string" },
                                adults = new { type = "integer" },
                                children = new { type = "integer" },
                                rooms = new { type = "integer" },
                                tripType = new { type = "string", @enum = new[] { "oneway", "twoway" } }
                            }
                        },
                        quickReplies = new
                        {
                            type = "array",
                            items = new { type = "string" }
                        },
                        supportPrefill = new
                        {
                            type = "object",
                            properties = new
                            {
                                subject = new { type = "string" },
                                message = new { type = "string" }
                            }
                        }
                    },
                    required = new[] { "reply", "intent", "vertical" }
                }
            }
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private ChatbotResponse? ParseAndSanitizeGeminiResponse(string rawGeminiEnvelope, DateOnly todayIst)
    {
        try
        {
            using var envelopeDoc = JsonDocument.Parse(rawGeminiEnvelope);
            if (!envelopeDoc.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                return null;
            }

            var firstCandidate = candidates[0];
            if (!firstCandidate.TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? jsonText = null;
            foreach (var part in parts.EnumerateArray())
            {
                var isThought = part.TryGetProperty("thought", out var thoughtProp) &&
                                thoughtProp.ValueKind == JsonValueKind.True;
                if (isThought) continue;

                if (part.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    var candidateText = textProp.GetString();
                    if (!string.IsNullOrWhiteSpace(candidateText))
                    {
                        jsonText = candidateText.Trim();
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(jsonText))
            {
                return null;
            }

            // Strip markdown code fences if ever returned
            if (jsonText.StartsWith("```", StringComparison.Ordinal))
            {
                jsonText = Regex.Replace(jsonText, @"^```(?:json)?\s*|\s*```$", "", RegexOptions.Singleline).Trim();
            }

            var structured = JsonSerializer.Deserialize<GeminiStructuredOutput>(jsonText, JsonOptions);
            if (structured == null || string.IsNullOrWhiteSpace(structured.Reply))
            {
                return null;
            }

            var actions = new List<ChatbotActionDto>();

            if (structured.SearchRequest != null && !string.IsNullOrWhiteSpace(structured.SearchRequest.Vertical))
            {
                var searchAction = _knowledge.BuildSearchAction(
                    structured.SearchRequest.Vertical,
                    structured.SearchRequest.From,
                    structured.SearchRequest.To,
                    structured.SearchRequest.DepartureDate,
                    structured.SearchRequest.ReturnDate,
                    structured.SearchRequest.Adults,
                    structured.SearchRequest.Children,
                    structured.SearchRequest.Rooms,
                    structured.SearchRequest.TripType,
                    todayIst);

                if (searchAction != null)
                {
                    actions.Add(searchAction);
                }
            }

            var safeSuggestedPath = _knowledge.SanitizeInternalPath(structured.SuggestedRoute);
            if (!string.IsNullOrWhiteSpace(safeSuggestedPath) &&
                actions.All(a => !string.Equals(a.Path, safeSuggestedPath, StringComparison.OrdinalIgnoreCase)))
            {
                var label = string.IsNullOrWhiteSpace(structured.SuggestedActionLabel)
                    ? GetDefaultLabelForPath(safeSuggestedPath)
                    : structured.SuggestedActionLabel.Trim();

                actions.Add(new ChatbotActionDto
                {
                    Type = safeSuggestedPath == "/contact-us" ? "support" : "navigate",
                    Label = label.Length > 60 ? label[..60] : label,
                    Path = safeSuggestedPath
                });
            }

            if (string.Equals(structured.Intent, "support_handoff", StringComparison.OrdinalIgnoreCase) &&
                actions.All(a => !a.Path.StartsWith("/contact-us", StringComparison.OrdinalIgnoreCase)))
            {
                actions.Add(new ChatbotActionDto
                {
                    Type = "support",
                    Label = "Contact Support",
                    Path = "/contact-us"
                });
            }

            var quickReplies = (structured.QuickReplies ?? new List<string>())
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q.Trim())
                .Select(q => q.Length > 60 ? q[..60] : q)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            string? disclaimer = null;
            if (structured.Intent is "travel_search" or "refund_help")
            {
                disclaimer = structured.Intent == "travel_search"
                    ? "Live fares, seats, and availability are shown on the search results page."
                    : "Final cancellation fees and refund eligibility are determined by the airline/operator and booking terms.";
            }

            ChatbotSupportPrefillDto? supportPrefill = null;
            if (structured.SupportPrefill != null &&
                (!string.IsNullOrWhiteSpace(structured.SupportPrefill.Subject) ||
                 !string.IsNullOrWhiteSpace(structured.SupportPrefill.Message)))
            {
                supportPrefill = new ChatbotSupportPrefillDto
                {
                    Subject = (structured.SupportPrefill.Subject ?? "Travel Assistance Request").Trim(),
                    Message = (structured.SupportPrefill.Message ?? string.Empty).Trim()
                };
            }

            return new ChatbotResponse
            {
                Success = true,
                HttpStatusCode = 200,
                Reply = structured.Reply.Trim(),
                Intent = string.IsNullOrWhiteSpace(structured.Intent) ? "policy_faq" : structured.Intent.Trim(),
                Vertical = string.IsNullOrWhiteSpace(structured.Vertical) ? "general" : structured.Vertical.Trim(),
                Actions = actions,
                QuickReplies = quickReplies,
                SupportPrefill = supportPrefill,
                Disclaimer = disclaimer
            };
        }
        catch
        {
            return null;
        }
    }

    private static string GetDefaultLabelForPath(string path)
    {
        if (path.StartsWith("/search/flights", StringComparison.OrdinalIgnoreCase) || path.Contains("tab=flights", StringComparison.OrdinalIgnoreCase))
            return "Search Flights";
        if (path.StartsWith("/search/buses", StringComparison.OrdinalIgnoreCase) || path.Contains("tab=buses", StringComparison.OrdinalIgnoreCase))
            return "Search Buses";
        if (path.StartsWith("/search/hotels", StringComparison.OrdinalIgnoreCase) || path.Contains("tab=hotels", StringComparison.OrdinalIgnoreCase))
            return "Search Hotels";
        if (path.StartsWith("/print-ticket", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/fetch-ticket", StringComparison.OrdinalIgnoreCase))
            return "Print / Fetch Ticket";
        if (path.StartsWith("/web-checkin", StringComparison.OrdinalIgnoreCase))
            return "Airline Web Check-In";
        if (path.StartsWith("/legal/refund", StringComparison.OrdinalIgnoreCase))
            return "View Refund Policy";
        if (path.StartsWith("/contact-us", StringComparison.OrdinalIgnoreCase))
            return "Contact Support";
        if (path.StartsWith("/dashboard", StringComparison.OrdinalIgnoreCase))
            return "Go to My Bookings";
        return "Open Page";
    }

    private sealed class GeminiStructuredOutput
    {
        public string? Reply { get; set; }
        public string? Intent { get; set; }
        public string? Vertical { get; set; }
        public string? SuggestedRoute { get; set; }
        public string? SuggestedActionLabel { get; set; }
        public GeminiSearchRequestDto? SearchRequest { get; set; }
        public List<string>? QuickReplies { get; set; }
        public GeminiSupportPrefillDto? SupportPrefill { get; set; }
    }

    private sealed class GeminiSearchRequestDto
    {
        public string? Vertical { get; set; }
        public string? From { get; set; }
        public string? To { get; set; }
        public string? DepartureDate { get; set; }
        public string? ReturnDate { get; set; }
        public int? Adults { get; set; }
        public int? Children { get; set; }
        public int? Rooms { get; set; }
        public string? TripType { get; set; }
    }

    private sealed class GeminiSupportPrefillDto
    {
        public string? Subject { get; set; }
        public string? Message { get; set; }
    }
}
