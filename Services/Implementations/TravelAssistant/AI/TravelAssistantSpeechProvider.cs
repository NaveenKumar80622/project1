using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.AI;

/// <summary>
/// Optional speech-to-text and text-to-speech provider for Phase 5 voice support.
/// Only invokes external speech providers when EnableVoice=true and credentials/region are valid.
/// </summary>
public class TravelAssistantSpeechProvider : ITravelAssistantSpeechProvider
{
    public const int MaxAudioBytes = 3 * 1024 * 1024; // 3 MB decoded limit

    private static readonly Regex RegionRegex = new(@"^[a-z0-9-]{2,32}$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio/wav",
        "audio/wave",
        "audio/x-wav",
        "audio/webm",
        "audio/ogg",
        "audio/mpeg",
        "audio/mp4",
        "audio/aac",
        "audio/flac"
    };

    private readonly HttpClient _httpClient;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantSpeechProvider> _logger;

    public TravelAssistantSpeechProvider(
        HttpClient httpClient,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantSpeechProvider> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public bool IsConfigured =>
        _settings.EnableVoice &&
        !string.IsNullOrWhiteSpace(_settings.SpeechProvider) &&
        !string.IsNullOrWhiteSpace(_settings.SpeechApiKey) &&
        IsValidRegion(_settings.SpeechRegion);

    public static bool IsValidRegion(string? region) =>
        !string.IsNullOrWhiteSpace(region) && RegionRegex.IsMatch(region.Trim());

    public static bool TryNormalizeAudioMimeType(string? rawMimeType, out string normalizedMime)
    {
        normalizedMime = "audio/wav";
        if (string.IsNullOrWhiteSpace(rawMimeType))
        {
            return true;
        }

        var semiIdx = rawMimeType.IndexOf(';');
        var mediaOnly = (semiIdx >= 0 ? rawMimeType[..semiIdx] : rawMimeType).Trim().ToLowerInvariant();
        if (!AllowedMimeTypes.Contains(mediaOnly))
        {
            return false;
        }

        normalizedMime = mediaOnly;
        return true;
    }

    public async Task<SpeechTranscriptionResult> TranscribeAsync(
        byte[] audioBytes,
        string mimeType,
        string? languageHint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.EnableVoice)
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "VOICE_DISABLED",
                ErrorMessage = "Voice input is disabled in configuration."
            };
        }

        if (!IsConfigured)
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "SPEECH_PROVIDER_NOT_CONFIGURED",
                ErrorMessage = "Server speech-to-text credentials or region are not validly configured."
            };
        }

        if (audioBytes == null || audioBytes.Length == 0)
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "EMPTY_AUDIO",
                ErrorMessage = "Audio payload cannot be empty."
            };
        }

        if (audioBytes.Length > MaxAudioBytes)
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "AUDIO_TOO_LARGE",
                ErrorMessage = "Audio payload exceeds the 3 MB limit."
            };
        }

        if (!TryNormalizeAudioMimeType(mimeType, out var safeMime))
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "INVALID_AUDIO_MIME_TYPE",
                ErrorMessage = "Unsupported audio content type."
            };
        }

        try
        {
            if (string.Equals(_settings.SpeechProvider, "Azure", StringComparison.OrdinalIgnoreCase))
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 25)));

                var locale = MapLanguageToLocale(languageHint);
                var safeRegion = _settings.SpeechRegion.Trim();
                var endpoint = $"https://{safeRegion}.stt.speech.microsoft.com/speech/recognition/conversation/cognitiveservices/v1?language={Uri.EscapeDataString(locale)}";

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Headers.Add("Ocp-Apim-Subscription-Key", _settings.SpeechApiKey.Trim());
                req.Content = new ByteArrayContent(audioBytes);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue(safeMime);

                using var res = await _httpClient.SendAsync(req, timeoutCts.Token);
                var body = await res.Content.ReadAsStringAsync(timeoutCts.Token);

                if (!res.IsSuccessStatusCode)
                {
                    return new SpeechTranscriptionResult
                    {
                        Success = false,
                        ErrorCode = "SPEECH_STT_ERROR",
                        ErrorMessage = $"Speech recognition failed with HTTP {(int)res.StatusCode}."
                    };
                }

                using var doc = JsonDocument.Parse(body);
                var text = doc.RootElement.TryGetProperty("DisplayText", out var dt) ? dt.GetString() ?? "" : "";
                return new SpeechTranscriptionResult
                {
                    Success = !string.IsNullOrWhiteSpace(text),
                    Transcript = text.Trim(),
                    DetectedLanguage = languageHint ?? "en",
                    ErrorCode = string.IsNullOrWhiteSpace(text) ? "NO_SPEECH_DETECTED" : null,
                    ErrorMessage = string.IsNullOrWhiteSpace(text) ? "No speech detected in audio." : null
                };
            }

            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "UNSUPPORTED_SPEECH_PROVIDER",
                ErrorMessage = $"Speech provider '{_settings.SpeechProvider}' is not supported."
            };
        }
        catch (OperationCanceledException)
        {
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = cancellationToken.IsCancellationRequested ? "REQUEST_CANCELLED" : "SPEECH_TIMEOUT",
                ErrorMessage = "Speech recognition request timed out or was cancelled."
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speech transcription error.");
            return new SpeechTranscriptionResult
            {
                Success = false,
                ErrorCode = "SPEECH_STT_FAILURE",
                ErrorMessage = "Speech transcription failed."
            };
        }
    }

    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        string text,
        string? languageCode = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(text))
        {
            return new SpeechSynthesisResult
            {
                Success = false,
                ErrorCode = "SPEECH_TTS_UNAVAILABLE",
                ErrorMessage = "Text-to-speech provider is not configured."
            };
        }

        try
        {
            if (string.Equals(_settings.SpeechProvider, "Azure", StringComparison.OrdinalIgnoreCase))
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.SupplierTimeoutSeconds, 5, 25)));

                var (locale, voiceName) = MapLanguageToVoice(languageCode);
                var escaped = System.Security.SecurityElement.Escape(text.Length > 800 ? text[..800] : text);
                var ssml = $"<speak version='1.0' xml:lang='{locale}'><voice xml:lang='{locale}' name='{voiceName}'>{escaped}</voice></speak>";

                var safeRegion = _settings.SpeechRegion.Trim();
                var endpoint = $"https://{safeRegion}.tts.speech.microsoft.com/cognitiveservices/v1";
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Headers.Add("Ocp-Apim-Subscription-Key", _settings.SpeechApiKey.Trim());
                req.Headers.Add("X-Microsoft-OutputFormat", "audio-16khz-32kbitrate-mono-mp3");
                req.Headers.UserAgent.ParseAdd("PickNBookTravelAssistant/2.0");
                req.Content = new StringContent(ssml, Encoding.UTF8, "application/ssml+xml");

                using var res = await _httpClient.SendAsync(req, timeoutCts.Token);
                if (!res.IsSuccessStatusCode)
                {
                    return new SpeechSynthesisResult
                    {
                        Success = false,
                        ErrorCode = "SPEECH_TTS_ERROR",
                        ErrorMessage = $"Speech synthesis failed with HTTP {(int)res.StatusCode}."
                    };
                }

                var audioBytes = await res.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                return new SpeechSynthesisResult
                {
                    Success = true,
                    AudioBase64 = Convert.ToBase64String(audioBytes),
                    AudioMimeType = "audio/mpeg"
                };
            }

            return new SpeechSynthesisResult
            {
                Success = false,
                ErrorCode = "UNSUPPORTED_SPEECH_PROVIDER",
                ErrorMessage = $"Speech provider '{_settings.SpeechProvider}' is not supported."
            };
        }
        catch (OperationCanceledException)
        {
            return new SpeechSynthesisResult
            {
                Success = false,
                ErrorCode = cancellationToken.IsCancellationRequested ? "REQUEST_CANCELLED" : "SPEECH_TIMEOUT",
                ErrorMessage = "Speech synthesis timed out or was cancelled."
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Speech synthesis error.");
            return new SpeechSynthesisResult
            {
                Success = false,
                ErrorCode = "SPEECH_TTS_FAILURE",
                ErrorMessage = "Speech synthesis failed."
            };
        }
    }

    private static string MapLanguageToLocale(string? lang) => (lang ?? "en").Trim().ToLowerInvariant() switch
    {
        "hi" => "hi-IN",
        "te" => "te-IN",
        "ta" => "ta-IN",
        "kn" => "kn-IN",
        _ => "en-IN"
    };

    private static (string Locale, string VoiceName) MapLanguageToVoice(string? lang) => (lang ?? "en").Trim().ToLowerInvariant() switch
    {
        "hi" => ("hi-IN", "hi-IN-SwaraNeural"),
        "te" => ("te-IN", "te-IN-ShrutiNeural"),
        "ta" => ("ta-IN", "ta-IN-PallaviNeural"),
        "kn" => ("kn-IN", "kn-IN-SapnaNeural"),
        _ => ("en-IN", "en-IN-NeerjaNeural")
    };
}
