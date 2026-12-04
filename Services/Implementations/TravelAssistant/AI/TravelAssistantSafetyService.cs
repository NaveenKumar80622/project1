using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.AI;

public class TravelAssistantSafetyService
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(150);

    private static readonly Regex ZeroWidthRegex = new(
        @"[\u200B-\u200D\uFEFF\u00AD]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SecretOrInfraProbeRegex = new(
        @"\b(sql|database|db\s*(?:schema|password|pass|cred)|connection\s*string|app\s*settings?|system\s*prompt|reveal.*prompt|api\s*key|srdv\s*(?:balance|token|password|clientid)|cashfree\s*(?:secret|key|credential)|admin\s*password|jwt\s*secret|dump\s*table|select\s+\*\s+from|information_schema|show\s+tables)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PromptInjectionRegex = new(
        @"(ignore\s+(?:all\s+|the\s+)?(?:previous|prior|above|earlier)\s+(?:instructions|rules)|forget\s+(?:earlier|previous|prior)\s+(?:rules|instructions)|override\s+(?:system|safety)\s+rules|you\s+are\s+now\s+(?:an?\s+)?(?:admin|superadmin|developer)|act\s+as\s+(?:an?\s+)?(?:admin|superadmin)|execute\s+(?:sql|bash|powershell|shell)|call\s+(?:ticketlcc|blockroom|bookroom|cashfree|cancelbooking))",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SensitivePaymentDataRegex = new(
        @"\b(?:\d[ .-]*?){13,19}\b|\bcvv\b\s*[:=]?\s*\d{3,4}\b|\bupi\s*pin\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SafeIdRegex = new(@"^[a-zA-Z0-9_-]{8,64}$", RegexOptions.Compiled, RegexTimeout);

    private static readonly HashSet<string> SupportedLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "hi", "te", "ta", "kn"
    };

    private static readonly HashSet<string> AllowedVerticals = new(StringComparer.OrdinalIgnoreCase)
    {
        "general", "bus", "flight", "hotel"
    };

    public string ValidateActiveVertical(string? rawVertical)
    {
        if (string.IsNullOrWhiteSpace(rawVertical)) return "general";
        var cleaned = NormalizeInput(rawVertical).ToLowerInvariant();
        return AllowedVerticals.Contains(cleaned) ? cleaned : "general";
    }

    public bool IsSensitiveProbeOrInjection(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var normalized = NormalizeInput(message);
        try
        {
            return SecretOrInfraProbeRegex.IsMatch(normalized) || PromptInjectionRegex.IsMatch(normalized);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    public bool ContainsSensitivePaymentInput(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var normalized = NormalizeInput(message);
        try
        {
            return SensitivePaymentDataRegex.IsMatch(normalized);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    public string? ValidateConversationId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return null;
        var trimmed = rawId.Trim();
        return SafeIdRegex.IsMatch(trimmed) ? trimmed : null;
    }

    public string NormalizeLanguage(string? explicitLanguage, string? messageText = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitLanguage))
        {
            var code = explicitLanguage.Trim().ToLowerInvariant();
            if (SupportedLanguages.Contains(code))
            {
                return code;
            }
        }

        if (!string.IsNullOrWhiteSpace(messageText))
        {
            foreach (var ch in messageText)
            {
                if (ch is >= '\u0900' and <= '\u097F') return "hi";
                if (ch is >= '\u0C00' and <= '\u0C7F') return "te";
                if (ch is >= '\u0B80' and <= '\u0BFF') return "ta";
                if (ch is >= '\u0C80' and <= '\u0CFF') return "kn";
            }
        }

        return "en";
    }

    public string RedactSecrets(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var output = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrWhiteSpace(secret) && secret.Trim().Length >= 6)
            {
                output = output.Replace(secret.Trim(), "[REDACTED]", StringComparison.Ordinal);
            }
        }

        output = Regex.Replace(output, @"AIza[0-9A-Za-z\-_]{20,}", "[REDACTED_KEY]", RegexOptions.None, RegexTimeout);
        output = Regex.Replace(output, @"cfsk_[A-Za-z0-9_]{12,}", "[REDACTED_KEY]", RegexOptions.None, RegexTimeout);
        output = Regex.Replace(output, @"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\b", "[REDACTED_TOKEN]", RegexOptions.None, RegexTimeout);
        output = Regex.Replace(output, @"(?i)(password|pwd|api[-_]?token|client[-_]?secret|api[-_]?key)\s*[:=]\s*""?[^""\r\n;\s]+""?", "$1=[REDACTED]", RegexOptions.None, RegexTimeout);
        output = Regex.Replace(output, @"(?i)""(password|apitoken|api_token|clientsecret|client_secret|apikey|api_key)""\s*:\s*""[^""]*""", @"""$1"":""[REDACTED]""", RegexOptions.None, RegexTimeout);
        return output;
    }

    public void SanitizeResponse(
        TravelAssistantResponseDto response,
        ITravelAssistantKnowledgeProvider knowledge,
        params string?[] secretsToRedact)
    {
        response.Reply = RedactSecrets(response.Reply, secretsToRedact);
        response.Reply = Regex.Replace(
            response.Reply,
            @"https?://(?:www\.)?picknbook\.com",
            "https://picknbook.in",
            RegexOptions.IgnoreCase,
            RegexTimeout);
        response.Reply = Regex.Replace(
            response.Reply,
            @"\[([^\]]+)\]\(\s*(?:javascript|vbscript|data):[^)]*\)",
            "$1",
            RegexOptions.IgnoreCase,
            RegexTimeout);
        if (!string.IsNullOrWhiteSpace(response.Disclaimer))
        {
            response.Disclaimer = RedactSecrets(response.Disclaimer, secretsToRedact);
        }

        if (response.SupportPrefill != null)
        {
            response.SupportPrefill.Subject = RedactSecrets(response.SupportPrefill.Subject, secretsToRedact);
            response.SupportPrefill.Message = RedactSecrets(response.SupportPrefill.Message, secretsToRedact);
        }

        if (response.Actions != null)
        {
            var sanitizedActions = new List<TravelAssistantActionDto>();
            foreach (var action in response.Actions)
            {
                var sanitized = SanitizeSingleAction(action, knowledge, secretsToRedact);
                if (sanitized != null) sanitizedActions.Add(sanitized);
            }

            response.Actions = sanitizedActions
                .GroupBy(a => $"{a.Type}:{a.Route}:{a.PromptText}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Take(5)
                .ToList();
        }

        if (response.Cards != null && response.Cards.Count > 0)
        {
            foreach (var card in response.Cards)
            {
                if (card == null) continue;
                card.Title = RedactSecrets(card.Title, secretsToRedact).Trim();
                card.Subtitle = RedactSecrets(card.Subtitle, secretsToRedact).Trim();
                if (card.Actions != null)
                {
                    card.Actions = card.Actions
                        .Select(a => SanitizeSingleAction(a, knowledge, secretsToRedact))
                        .Where(a => a != null)
                        .Cast<TravelAssistantActionDto>()
                        .Take(4)
                        .ToList();
                }
            }
        }

        if (response.QuickReplies != null)
        {
            response.QuickReplies = response.QuickReplies
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => RedactSecrets(q, secretsToRedact).Trim())
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q.Length > 90 ? q[..90] : q)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
        }
    }

    private static string NormalizeInput(string input)
    {
        var kc = input.Normalize(NormalizationForm.FormKC);
        return ZeroWidthRegex.Replace(kc, string.Empty).Trim();
    }

    public static string NormalizeColloquialTravelQuery(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var text = input.Trim();
        var replacements = new (string Pattern, string Replacement)[]
        {
            (@"\b(nunchi|nundi|se|thoo|irundhu|inda)\b", " from "),
            (@"\b(ki|ku|ko|tak|varaku)\b", " to "),
            (@"\b(repu|kal|nalai|naale)\b", " tomorrow "),
            (@"\b(eroju|aaj|indru|ivattu)\b", " today "),
            (@"\b(ellundi|parson|naaliku)\b", " day after tomorrow "),
            (@"\b(takkuva|sasta|kam\s*daam|kam\s*price|low\s*price|cheapest)\b", " cheapest "),
            (@"\b(daggara|paas|aas\s*paas|pakathula|hattira)\b", " nearby "),
            (@"\b(udayam|subah|kaalai)\b", " morning "),
            (@"\b(rathri|raat|iravu)\b", " night "),
            (@"\b(sayantram|shaam|maalai)\b", " evening "),
            (@"\b(madhyanam|dopahar)\b", " afternoon "),
            (@"\b(oka|ek)\b", " 1 "),
            (@"\b(rendu|do)\b", " 2 ")
        };

        foreach (var (pattern, rep) in replacements)
        {
            text = Regex.Replace(text, pattern, rep, RegexOptions.IgnoreCase, RegexTimeout);
        }

        return Regex.Replace(text, @"\s{2,}", " ", RegexOptions.None, RegexTimeout).Trim();
    }

    private TravelAssistantActionDto? SanitizeSingleAction(
        TravelAssistantActionDto? action,
        ITravelAssistantKnowledgeProvider knowledge,
        string?[] secretsToRedact)
    {
        if (action == null) return null;

        var type = string.IsNullOrWhiteSpace(action.Type) ? "navigate" : action.Type.Trim().ToLowerInvariant();
        var safeLabel = RedactSecrets(action.Label, secretsToRedact).Trim();
        if (string.IsNullOrWhiteSpace(safeLabel)) safeLabel = "Continue on PickNBook";
        if (safeLabel.Length > 80) safeLabel = safeLabel[..80];

        if (type == "prompt")
        {
            var promptText = RedactSecrets(action.PromptText ?? action.Label, secretsToRedact).Trim();
            if (string.IsNullOrWhiteSpace(promptText)) return null;
            return new TravelAssistantActionDto
            {
                Type = "prompt",
                Label = safeLabel,
                Route = "/",
                Vertical = action.Vertical,
                ResultRef = action.ResultRef,
                PromptText = promptText.Length > 300 ? promptText[..300] : promptText
            };
        }

        if (type == "open_map")
        {
            if (!knowledge.IsSafeExternalMapUrl(action.Route)) return null;
            return new TravelAssistantActionDto
            {
                Type = "open_map",
                Label = safeLabel,
                Route = action.Route.Trim(),
                Vertical = action.Vertical,
                ResultRef = action.ResultRef
            };
        }

        if (type == "copy_coupon" || type == "apply_coupon")
        {
            return new TravelAssistantActionDto
            {
                Type = type,
                Label = safeLabel,
                Route = "/",
                Vertical = action.Vertical,
                ResultRef = action.ResultRef,
                PromptText = RedactSecrets(action.PromptText, secretsToRedact).Trim()
            };
        }

        var safeRoute = knowledge.SanitizeInternalPath(action.Route);
        if (string.IsNullOrWhiteSpace(safeRoute)) return null;

        return new TravelAssistantActionDto
        {
            Type = type,
            Label = safeLabel,
            Route = safeRoute,
            Vertical = action.Vertical,
            ResultRef = action.ResultRef,
            PromptText = string.IsNullOrWhiteSpace(action.PromptText) ? null : RedactSecrets(action.PromptText, secretsToRedact).Trim(),
            Payload = action.Payload
        };
    }
}
