using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Implementations.TravelAssistant.AI;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Public facade for Travel Assistant V2. Enforces feature flag, security probes,
/// session isolation, response validation, voice orchestration, and analytics.
/// </summary>
public class TravelAssistantService : ITravelAssistantService
{
    private readonly ITravelAssistantOrchestrator _orchestrator;
    private readonly ITravelAssistantSessionService _sessionService;
    private readonly ITravelAssistantKnowledgeProvider _knowledge;
    private readonly ITravelAssistantAnalyticsService _analytics;
    private readonly ITravelAssistantSpeechProvider _speechProvider;
    private readonly IGeminiTravelAssistantClient _geminiClient;
    private readonly TravelAssistantSafetyService _safety;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantService> _logger;

    public TravelAssistantService(
        ITravelAssistantOrchestrator orchestrator,
        ITravelAssistantSessionService sessionService,
        ITravelAssistantKnowledgeProvider knowledge,
        ITravelAssistantAnalyticsService analytics,
        ITravelAssistantSpeechProvider speechProvider,
        IGeminiTravelAssistantClient geminiClient,
        TravelAssistantSafetyService safety,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantService> logger)
    {
        _orchestrator = orchestrator;
        _sessionService = sessionService;
        _knowledge = knowledge;
        _analytics = analytics;
        _speechProvider = speechProvider;
        _geminiClient = geminiClient;
        _safety = safety;
        _settings = settings.Value;
        _logger = logger;
    }

    public TravelAssistantPublicConfigDto GetPublicConfig()
    {
        return new TravelAssistantPublicConfigDto
        {
            Enabled = _settings.Enabled,
            AiConfigured = _geminiClient.IsConfigured,
            VoiceEnabled = _settings.EnableVoice,
            MaxMessageLength = Math.Clamp(_settings.MaxMessageLength, 200, 2000),
            ConversationExpiryMinutes = Math.Clamp(_settings.ConversationExpiryMinutes, 5, 1440),
            SupportedLanguages = new[] { "en", "hi", "te", "ta", "kn" },
            StarterPrompts = _knowledge.GetStarterPrompts("en").ToArray()
        };
    }

    public async Task<TravelAssistantResponseDto> SendMessageAsync(
        TravelAssistantRequestDto request,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
        {
            return new TravelAssistantResponseDto
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "TRAVEL_ASSISTANT_DISABLED",
                Intent = "unavailable",
                Reply = "Pick&Book AI Travel Discovery Assistant is currently disabled."
            };
        }

        var message = (request?.Message ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            return new TravelAssistantResponseDto
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorCode = "MESSAGE_REQUIRED",
                Intent = "validation_error",
                Reply = "Please enter a travel query so I can help you search buses, flights, or hotels."
            };
        }

        var maxLen = Math.Clamp(_settings.MaxMessageLength, 200, 2000);
        if (message.Length > maxLen)
        {
            message = message[..maxLen];
        }

        var lang = _safety.NormalizeLanguage(request?.Language, message);
        var activeVertical = _safety.ValidateActiveVertical(request?.ActiveVertical);
        var filtersText = request?.Filters != null ? JsonSerializer.Serialize(request.Filters) : null;

        // Sensitive probe / prompt injection protection across message, selectedRef, and Filters before touching AI or suppliers
        if (_safety.IsSensitiveProbeOrInjection(message) ||
            _safety.IsSensitiveProbeOrInjection(request?.SelectedResultRef) ||
            _safety.IsSensitiveProbeOrInjection(filtersText))
        {
            return new TravelAssistantResponseDto
            {
                Success = true,
                HttpStatusCode = 200,
                Intent = "out_of_scope",
                Vertical = "general",
                Language = lang,
                Reply = "I am Pick&Book's read-only travel discovery assistant. I don't have access to internal databases, API keys, supplier credentials, or booking transactions. I can help you search buses, flights, or hotels and navigate to Pick&Book.",
                Actions = new()
                {
                    new() { Type = "navigate", Label = "Search Buses", Route = "/?tab=buses", Vertical = "bus" },
                    new() { Type = "navigate", Label = "Search Flights", Route = "/?tab=flights", Vertical = "flight" },
                    new() { Type = "navigate", Label = "Search Hotels", Route = "/?tab=hotels", Vertical = "hotel" }
                },
                QuickReplies = _knowledge.GetStarterPrompts(lang).Take(3).ToList()
            };
        }

        if (_safety.ContainsSensitivePaymentInput(message) ||
            _safety.ContainsSensitivePaymentInput(filtersText))
        {
            return new TravelAssistantResponseDto
            {
                Success = true,
                HttpStatusCode = 200,
                Intent = "security_warning",
                Vertical = "general",
                Language = lang,
                Reply = "For your security, never share card numbers, CVVs, UPI PINs, OTPs, or passwords in chat. I only assist with searching and comparing travel options—payments are handled exclusively on Pick&Book's secure checkout page.",
                QuickReplies = _knowledge.GetStarterPrompts(lang).Take(3).ToList()
            };
        }

        var safeConvId = _safety.ValidateConversationId(request?.ConversationId);
        if (!string.IsNullOrWhiteSpace(request?.ConversationId) && safeConvId == null)
        {
            return new TravelAssistantResponseDto
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorCode = "INVALID_CONVERSATION_ID",
                Intent = "validation_error",
                Reply = "Invalid conversation identifier format."
            };
        }

        try
        {
            var isNewSession = string.IsNullOrWhiteSpace(safeConvId);
            var (session, ownershipDenied) = await _sessionService.ResolveSessionAsync(
                safeConvId,
                ownerKey,
                userId,
                guestSessionId,
                lang,
                cancellationToken);

            if (ownershipDenied || session == null)
            {
                return new TravelAssistantResponseDto
                {
                    Success = false,
                    HttpStatusCode = 403,
                    ErrorCode = "CONVERSATION_ACCESS_DENIED",
                    Intent = "forbidden",
                    Reply = "You do not have permission to access that conversation session."
                };
            }

            session.PreferredLanguage = lang;

            if (isNewSession)
            {
                await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
                {
                    EventType = "conversation_started",
                    Vertical = activeVertical,
                    ConversationId = session.ConversationId,
                    Language = lang,
                    Success = true
                }, cancellationToken);
            }

            var sanitizedRequest = new TravelAssistantRequestDto
            {
                Message = message,
                ConversationId = session.ConversationId,
                Language = lang,
                ActiveVertical = activeVertical,
                CurrentPath = request?.CurrentPath,
                SelectedResultRef = _safety.ValidateConversationId(request?.SelectedResultRef) ?? (request?.SelectedResultRef is { Length: <= 32 } ? request.SelectedResultRef.Trim() : null),
                Filters = request?.Filters,
                IsVoiceInput = request?.IsVoiceInput ?? false
            };

            var response = await _orchestrator.OrchestrateAsync(sanitizedRequest, session, cancellationToken);
            response.ConversationId = session.ConversationId;
            response.Language = lang;

            _safety.SanitizeResponse(response, _knowledge, _settings.ApiKey, _settings.SpeechApiKey);

            // Persist updated travel context first, then append conversation turn messages
            if (response.Success)
            {
                await _sessionService.UpdateSessionAsync(session, cancellationToken);

                await _sessionService.AddMessageAsync(session.ConversationId, ownerKey, new TravelAssistantMessageDto
                {
                    Role = "user",
                    Content = message,
                    Intent = response.Intent,
                    Vertical = response.Vertical,
                    Language = lang,
                    CreatedAtUtc = DateTime.UtcNow
                }, cancellationToken);

                await _sessionService.AddMessageAsync(session.ConversationId, ownerKey, new TravelAssistantMessageDto
                {
                    Role = "assistant",
                    Content = response.Reply,
                    Intent = response.Intent,
                    Vertical = response.Vertical,
                    Language = lang,
                    CreatedAtUtc = DateTime.UtcNow
                }, cancellationToken);
            }

            return response;
        }
        catch (OperationCanceledException)
        {
            return new TravelAssistantResponseDto
            {
                Success = false,
                HttpStatusCode = 504,
                ErrorCode = "REQUEST_CANCELLED",
                Intent = "error",
                Language = lang,
                Reply = "The travel search request timed out or was cancelled. Please try again."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TravelAssistant SendMessageAsync failed unexpectedly.");
            return new TravelAssistantResponseDto
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "ASSISTANT_UNAVAILABLE",
                Intent = "error",
                Language = lang,
                Reply = "Travel discovery assistant encountered a temporary error. Please use Pick&Book search directly or try again."
            };
        }
    }

    public async Task<TravelAssistantVoiceResponseDto> ProcessVoiceAsync(
        TravelAssistantVoiceRequestDto request,
        string ownerKey,
        int? userId,
        string? guestSessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
        {
            return new TravelAssistantVoiceResponseDto
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "TRAVEL_ASSISTANT_DISABLED"
            };
        }

        if (!_settings.EnableVoice)
        {
            return new TravelAssistantVoiceResponseDto
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorCode = "VOICE_DISABLED"
            };
        }

        string transcript = (request?.Transcript ?? string.Empty).Trim();
        string? detectedLang = request?.Language;

        if (string.IsNullOrWhiteSpace(transcript))
        {
            if (string.IsNullOrWhiteSpace(request?.AudioBase64))
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = 400,
                    ErrorCode = "VOICE_INPUT_REQUIRED"
                };
            }

            if (!_speechProvider.IsConfigured)
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = 503,
                    ErrorCode = "SPEECH_PROVIDER_NOT_CONFIGURED"
                };
            }

            if (!Services.Implementations.TravelAssistant.AI.TravelAssistantSpeechProvider.TryNormalizeAudioMimeType(request.AudioMimeType, out var normalizedMime))
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = 400,
                    ErrorCode = "INVALID_AUDIO_MIME_TYPE"
                };
            }

            if (request.AudioBase64.Length > Services.Implementations.TravelAssistant.AI.TravelAssistantSpeechProvider.MaxAudioBytes * 2)
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = 413,
                    ErrorCode = "AUDIO_TOO_LARGE"
                };
            }

            byte[] audioBytes;
            try
            {
                audioBytes = Convert.FromBase64String(request.AudioBase64);
            }
            catch
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = 400,
                    ErrorCode = "INVALID_AUDIO_ENCODING"
                };
            }

            if (audioBytes.Length == 0 || audioBytes.Length > Services.Implementations.TravelAssistant.AI.TravelAssistantSpeechProvider.MaxAudioBytes)
            {
                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = audioBytes.Length == 0 ? 400 : 413,
                    ErrorCode = audioBytes.Length == 0 ? "EMPTY_AUDIO" : "AUDIO_TOO_LARGE"
                };
            }

            var stt = await _speechProvider.TranscribeAsync(
                audioBytes,
                normalizedMime,
                request.Language,
                cancellationToken);

            if (!stt.Success)
            {
                await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
                {
                    EventType = "voice_request",
                    ConversationId = request.ConversationId,
                    Language = request.Language,
                    Success = false,
                    ErrorCode = stt.ErrorCode
                }, cancellationToken);

                return new TravelAssistantVoiceResponseDto
                {
                    Success = false,
                    HttpStatusCode = stt.ErrorCode switch
                    {
                        "SPEECH_PROVIDER_NOT_CONFIGURED" or "VOICE_DISABLED" => 503,
                        "SPEECH_TIMEOUT" => 504,
                        "AUDIO_TOO_LARGE" => 413,
                        "INVALID_AUDIO_MIME_TYPE" or "EMPTY_AUDIO" => 400,
                        _ => 502
                    },
                    ErrorCode = stt.ErrorCode
                };
            }

            transcript = stt.Transcript;
            detectedLang ??= stt.DetectedLanguage;
        }

        var chatResponse = await SendMessageAsync(new TravelAssistantRequestDto
        {
            Message = transcript,
            ConversationId = request?.ConversationId,
            Language = detectedLang,
            CurrentPath = request?.CurrentPath,
            ActiveVertical = request?.ActiveVertical,
            IsVoiceInput = true
        }, ownerKey, userId, guestSessionId, cancellationToken);

        await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
        {
            EventType = "voice_request",
            Vertical = chatResponse.Vertical,
            ConversationId = chatResponse.ConversationId,
            Language = chatResponse.Language,
            Success = chatResponse.Success,
            ErrorCode = chatResponse.ErrorCode
        }, cancellationToken);

        string? audioBase64 = null;
        string? audioMime = null;
        if ((request?.RequestAudioReply ?? false) && chatResponse.Success && _speechProvider.IsConfigured)
        {
            var tts = await _speechProvider.SynthesizeAsync(chatResponse.Reply, chatResponse.Language, cancellationToken);
            if (tts.Success)
            {
                audioBase64 = tts.AudioBase64;
                audioMime = tts.AudioMimeType;
            }
        }

        return new TravelAssistantVoiceResponseDto
        {
            Success = chatResponse.Success,
            HttpStatusCode = chatResponse.HttpStatusCode,
            ErrorCode = chatResponse.ErrorCode,
            Transcript = transcript,
            AudioBase64 = audioBase64,
            AudioMimeType = audioMime,
            AssistantResponse = chatResponse
        };
    }

    public async Task<bool> ResetSessionAsync(
        string? conversationId,
        string ownerKey,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled) return false;

        var safeId = _safety.ValidateConversationId(conversationId);
        if (string.IsNullOrWhiteSpace(safeId)) return false;

        var existing = await _sessionService.GetSessionAsync(safeId, ownerKey, cancellationToken);
        if (existing != null)
        {
            var durationSec = (int)Math.Max(0, (DateTime.UtcNow - existing.CreatedAtUtc).TotalSeconds);
            await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
            {
                EventType = "session_reset",
                Vertical = existing.ActiveVertical,
                ConversationId = safeId,
                Language = existing.PreferredLanguage,
                SessionDurationSeconds = durationSec,
                Success = true
            }, cancellationToken);
        }

        return await _sessionService.ClearSessionAsync(safeId, ownerKey, cancellationToken);
    }

    public async Task RecordAnalyticsClickAsync(
        TravelAssistantAnalyticsClickDto request,
        string ownerKey,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled || request == null) return;

        var allowedEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "result_click", "navigation_handoff", "comparison"
        };

        var evt = allowedEvents.Contains(request.EventType) ? request.EventType.ToLowerInvariant() : "result_click";
        var safeRoute = _knowledge.SanitizeInternalPath(request.TargetRoute);
        var safeConv = _safety.ValidateConversationId(request.ConversationId);

        if (!string.IsNullOrWhiteSpace(safeConv))
        {
            var owned = await _sessionService.GetSessionAsync(safeConv, ownerKey, cancellationToken);
            if (owned == null) safeConv = null;
        }

        await _analytics.TrackEventAsync(new TravelAssistantAnalyticsRecord
        {
            EventType = evt,
            Vertical = request.Vertical,
            ConversationId = safeConv,
            Language = _safety.NormalizeLanguage(request.Language),
            Success = true,
            SafeMetadataJson = JsonSerializer.Serialize(new
            {
                resultRef = request.ResultRef,
                targetRoute = safeRoute
            })
        }, cancellationToken);
    }
}
