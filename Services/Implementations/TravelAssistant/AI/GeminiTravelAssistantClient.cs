using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.AI;

/// <summary>
/// Gemini client for Travel Assistant V2 powered by the official Google.GenAI SDK
/// and backed by IHttpClientFactory resilience handlers with strict request-budget and cancellation guards.
/// </summary>
public class GeminiTravelAssistantClient : IGeminiTravelAssistantClient
{
    public const string ResilientHttpClientName = "TravelAssistantGemini";

    private readonly TravelAssistantSettings _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TravelAssistantSafetyService _safety;
    private readonly ILogger<GeminiTravelAssistantClient> _logger;

    public GeminiTravelAssistantClient(
        IOptions<TravelAssistantSettings> settings,
        IHttpClientFactory httpClientFactory,
        TravelAssistantSafetyService safety,
        ILogger<GeminiTravelAssistantClient> logger)
    {
        _settings = settings.Value;
        _httpClientFactory = httpClientFactory;
        _safety = safety;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.ApiKey);

    public async Task<GeminiTurnResult> GenerateTurnAsync(
        GeminiTurnRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new GeminiTurnResult
            {
                Success = false,
                StatusCode = HttpStatusCode.ServiceUnavailable,
                ErrorCode = "AI_KEY_MISSING",
                ErrorSummary = "Travel Assistant Gemini API key is not configured.",
                RequestsExecuted = 0
            };
        }

        var maxBudget = Math.Max(1, request.MaxRequestsBudget);
        var candidateModels = new[]
        {
            string.IsNullOrWhiteSpace(_settings.Model) ? "gemini-2.5-flash" : _settings.Model.Trim(),
            _settings.FallbackModel?.Trim() ?? string.Empty,
            _settings.SecondaryFallbackModel?.Trim() ?? string.Empty
        }
        .Where(m => !string.IsNullOrWhiteSpace(m))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(maxBudget)
        .ToList();

        var timeoutSeconds = Math.Clamp(_settings.RequestTimeoutSeconds, 5, 60);
        HttpOptions httpOptions = new()
        {
            Timeout = timeoutSeconds * 1000
        };
        if (!string.IsNullOrWhiteSpace(_settings.EndpointBaseUrl))
        {
            var baseUrl = _settings.EndpointBaseUrl.Trim().TrimEnd('/');
            if (baseUrl.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = baseUrl[..^7];
                httpOptions.ApiVersion = "v1beta";
            }
            else if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = baseUrl[..^3];
                httpOptions.ApiVersion = "v1";
            }
            httpOptions.BaseUrl = baseUrl;
        }

        ClientOptions clientOptions = new()
        {
            HttpClientFactory = () => _httpClientFactory.CreateClient(ResilientHttpClientName)
        };

        using var genAiClient = new Client(
            apiKey: _settings.ApiKey.Trim(),
            httpOptions: httpOptions,
            clientOptions: clientOptions);

        var config = new GenerateContentConfig
        {
            Temperature = (float)Math.Clamp(_settings.Temperature, 0.0, 1.0),
            MaxOutputTokens = Math.Clamp(_settings.MaxOutputTokens, 256, 4096),
            SystemInstruction = new Content
            {
                Parts = new List<Part> { new() { Text = request.SystemInstruction } }
            }
        };

        if (_settings.ThinkingBudget > 0)
        {
            config.ThinkingConfig = new ThinkingConfig
            {
                ThinkingBudget = Math.Clamp(_settings.ThinkingBudget, 0, 4096)
            };
        }

        if (!request.ForceNoTools && request.Tools.Count > 0)
        {
            config.Tools = new List<Tool>
            {
                new() { FunctionDeclarations = request.Tools }
            };
            config.ToolConfig = new ToolConfig
            {
                FunctionCallingConfig = new FunctionCallingConfig
                {
                    Mode = request.AllowedFunctionNames.Count > 0
                        ? FunctionCallingConfigMode.Validated
                        : FunctionCallingConfigMode.Auto,
                    AllowedFunctionNames = request.AllowedFunctionNames.Count > 0
                        ? request.AllowedFunctionNames
                        : null
                }
            };
        }

        var sw = Stopwatch.StartNew();
        HttpStatusCode lastStatus = HttpStatusCode.BadGateway;
        string? lastErrorCode = "AI_UPSTREAM_ERROR";
        string? lastSummary = null;
        int requestsExecuted = 0;

        for (int i = 0; i < candidateModels.Count && requestsExecuted < maxBudget; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                lastStatus = HttpStatusCode.RequestTimeout;
                lastErrorCode = "AI_CANCELLED";
                lastSummary = "Request was cancelled by the caller.";
                break;
            }

            var model = candidateModels[i];
            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            turnCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            requestsExecuted++;

            try
            {
                var response = await genAiClient.Models.GenerateContentAsync(
                    model: model,
                    contents: request.Contents,
                    config: config,
                    cancellationToken: turnCts.Token);

                var parsed = MapResponse(response, model, (int)sw.ElapsedMilliseconds, requestsExecuted);
                if (parsed.Success)
                {
                    return parsed;
                }

                lastStatus = parsed.StatusCode;
                lastErrorCode = parsed.ErrorCode;
                lastSummary = parsed.ErrorSummary;
                if (parsed.ErrorCode == "AI_CONTENT_BLOCKED")
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    lastStatus = HttpStatusCode.RequestTimeout;
                    lastErrorCode = "AI_CANCELLED";
                    lastSummary = "Request was cancelled.";
                    _logger.LogInformation("TravelAssistant Gemini call cancelled by caller for model {Model}.", model);
                    break;
                }

                lastStatus = HttpStatusCode.GatewayTimeout;
                lastErrorCode = "AI_TIMEOUT";
                lastSummary = $"Gemini timed out after {timeoutSeconds}s on model {model}.";
                _logger.LogWarning("TravelAssistant Gemini timeout for model {Model} after {Timeout}s.", model, timeoutSeconds);
                break; // Do not multiply full timeouts across remaining fallback models
            }
            catch (ClientError ce)
            {
                lastStatus = (HttpStatusCode)ce.StatusCode;
                lastErrorCode = MapErrorCode(lastStatus);
                lastSummary = _safety.RedactSecrets(ce.Message, _settings.ApiKey);
                _logger.LogWarning("TravelAssistant Gemini ClientError ({Status}) for {Model}: {Summary}", ce.StatusCode, model, lastSummary);

                var retryable = lastStatus is HttpStatusCode.NotFound
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.RequestTimeout;

                if (!retryable || i == candidateModels.Count - 1)
                {
                    break;
                }
            }
            catch (ServerError se)
            {
                lastStatus = (HttpStatusCode)se.StatusCode;
                lastErrorCode = MapErrorCode(lastStatus);
                lastSummary = _safety.RedactSecrets(se.Message, _settings.ApiKey);
                _logger.LogWarning("TravelAssistant Gemini ServerError ({Status}) for {Model}: {Summary}", se.StatusCode, model, lastSummary);

                if (i == candidateModels.Count - 1)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                lastStatus = HttpStatusCode.BadGateway;
                lastErrorCode = "AI_UPSTREAM_ERROR";
                lastSummary = _safety.RedactSecrets(ex.Message, _settings.ApiKey);
                _logger.LogWarning("TravelAssistant Gemini call failed for model {Model} ({ExType}): {Summary}", model, ex.GetType().Name, lastSummary);
                if (i == candidateModels.Count - 1) break;
            }
        }

        sw.Stop();
        return new GeminiTurnResult
        {
            Success = false,
            StatusCode = lastStatus,
            ErrorCode = lastErrorCode,
            ErrorSummary = lastSummary ?? "AI provider failed to respond.",
            LatencyMs = (int)sw.ElapsedMilliseconds,
            RequestsExecuted = requestsExecuted
        };
    }

    private static GeminiTurnResult MapResponse(GenerateContentResponse? response, string model, int latencyMs, int requestsExecuted)
    {
        var candidate = response?.Candidates?.FirstOrDefault();
        var finishReason = candidate?.FinishReason?.ToString();

        if (!string.IsNullOrWhiteSpace(finishReason) &&
            (finishReason.Contains("SAFETY", StringComparison.OrdinalIgnoreCase) ||
             finishReason.Contains("PROHIBITED", StringComparison.OrdinalIgnoreCase) ||
             finishReason.Contains("BLOCKLIST", StringComparison.OrdinalIgnoreCase)))
        {
            return new GeminiTurnResult
            {
                Success = false,
                StatusCode = HttpStatusCode.UnprocessableEntity,
                ErrorCode = "AI_CONTENT_BLOCKED",
                ErrorSummary = $"Response blocked by safety policy ({finishReason}).",
                ModelUsed = model,
                LatencyMs = latencyMs,
                RequestsExecuted = requestsExecuted
            };
        }

        var content = candidate?.Content;
        if (content == null || content.Parts == null || content.Parts.Count == 0)
        {
            return new GeminiTurnResult
            {
                Success = false,
                StatusCode = HttpStatusCode.BadGateway,
                ErrorCode = "AI_EMPTY_RESPONSE",
                ErrorSummary = "Gemini returned no content parts.",
                ModelUsed = model,
                LatencyMs = latencyMs,
                RequestsExecuted = requestsExecuted
            };
        }

        var functionCalls = new List<GeminiFunctionCallRequest>();
        var textParts = new List<string>();

        foreach (var part in content.Parts)
        {
            if (part == null || part.Thought == true) continue;

            if (part.FunctionCall != null && !string.IsNullOrWhiteSpace(part.FunctionCall.Name))
            {
                var argsJson = part.FunctionCall.Args != null
                    ? JsonSerializer.SerializeToElement(part.FunctionCall.Args)
                    : JsonSerializer.SerializeToElement(new { });

                functionCalls.Add(new GeminiFunctionCallRequest
                {
                    Id = part.FunctionCall.Id,
                    Name = part.FunctionCall.Name.Trim(),
                    Arguments = argsJson
                });
            }
            else if (!string.IsNullOrWhiteSpace(part.Text))
            {
                textParts.Add(part.Text.Trim());
            }
        }

        return new GeminiTurnResult
        {
            Success = true,
            StatusCode = HttpStatusCode.OK,
            ModelUsed = model,
            LatencyMs = latencyMs,
            RequestsExecuted = requestsExecuted,
            Text = textParts.Count > 0 ? string.Join("\n", textParts) : null,
            ModelContent = content,
            FunctionCalls = functionCalls
        };
    }

    private static string MapErrorCode(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "AI_AUTH_ERROR",
        HttpStatusCode.TooManyRequests => "AI_RATE_LIMIT",
        HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => "AI_TIMEOUT",
        HttpStatusCode.ServiceUnavailable => "AI_UNAVAILABLE",
        _ => "AI_UPSTREAM_ERROR"
    };
}
