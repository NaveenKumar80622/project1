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

    public static string MaskPayload(string payload, int maxLength = 10000)
    {
        if (string.IsNullOrWhiteSpace(payload)) return payload;

        // Mask string values of sensitive JSON keys
        var patternStr = $@"""({JoinedSensitivePattern})""\s*:\s*""([^""]*)""";
        payload = Regex.Replace(payload, patternStr, @"""$1"": ""***MASKED***""", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

        // Mask numeric/boolean values of sensitive JSON keys
        var patternNum = $@"""({JoinedSensitivePattern})""\s*:\s*([0-9\.]+)";
        payload = Regex.Replace(payload, patternNum, @"""$1"": ""***MASKED***""", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

        // Mask inline Bearer/Basic/API keys if present
        payload = Regex.Replace(payload, @"AIza[0-9A-Za-z\-_]{20,}", "***MASKED_KEY***", RegexOptions.None, TimeSpan.FromMilliseconds(100));
        payload = Regex.Replace(payload, @"cfsk_[A-Za-z0-9_]{12,}", "***MASKED_KEY***", RegexOptions.None, TimeSpan.FromMilliseconds(100));

        if (maxLength > 0 && payload.Length > maxLength)
        {
            payload = payload.Substring(0, maxLength) + $"... [TRUNCATED, original size: {payload.Length} chars]";
        }

        return payload;
    }
}
