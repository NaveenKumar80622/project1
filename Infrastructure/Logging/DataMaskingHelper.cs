using System;
using System.Text.RegularExpressions;

namespace PickNBook.Api.Infrastructure.Logging;

public static class DataMaskingHelper
{
    private static readonly string[] SensitiveKeys =
    {
        "password",
        "pass",
        "pwd",
        "token",
        "apitoken",
        "api_token",
        "api-token",
        "apikey",
        "api_key",
        "api-key",
        "username",
        "user_name",
        "clientid",
        "client_id",
        "clientsecret",
        "client_secret",
        "secret",
        "cvv",
        "cardnumber",
        "card_number",
        "creditcard",
        "authorization",
        "bearer",
        "pan",
        "aadhaar",
        "passport",
        "passportno"
    };

    private static readonly string JoinedSensitivePattern = string.Join("|", SensitiveKeys);

    private static readonly Regex SensitiveStringRegex = new(
        $@"""({JoinedSensitivePattern})""\s*:\s*""([^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex SensitiveNumericRegex = new(
        $@"""({JoinedSensitivePattern})""\s*:\s*([0-9\.]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex GoogleApiKeyRegex = new(
        @"AIza[0-9A-Za-z\-_]{20,}",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(500));

    private static readonly Regex CashfreeKeyRegex = new(
        @"cfsk_[A-Za-z0-9_]{12,}",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(500));

    public static string MaskPayload(string payload, int maxLength = 10000)
    {
        if (string.IsNullOrWhiteSpace(payload)) return payload;

        int originalLength = payload.Length;
        bool wasTruncated = maxLength > 0 && originalLength > maxLength;
        string working = wasTruncated ? payload[..maxLength] : payload;

        try
        {
            // Mask string values of sensitive JSON keys
            working = SensitiveStringRegex.Replace(working, @"""$1"": ""***MASKED***""");

            // Mask numeric/boolean values of sensitive JSON keys
            working = SensitiveNumericRegex.Replace(working, @"""$1"": ""***MASKED***""");

            // Mask inline Bearer/Basic/API keys if present
            working = GoogleApiKeyRegex.Replace(working, "***MASKED_KEY***");
            working = CashfreeKeyRegex.Replace(working, "***MASKED_KEY***");
        }
        catch (RegexMatchTimeoutException)
        {
            return $"[Payload masking timed out, size: {originalLength} chars]";
        }

        if (wasTruncated)
        {
            working += $"... [TRUNCATED, original size: {originalLength} chars]";
        }

        return working;
    }
}
