using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using PickNBook.Api.Helpers;
using PickNBook.Api.Models.DTOs.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools;

internal static class TravelAssistantToolHelpers
{
    public static DateOnly TodayIst() => DateOnly.FromDateTime(IndiaTimeHelper.ToIst(DateTime.UtcNow));

    public static bool TryResolveTravelDate(string? rawDate, DateOnly todayIst, out DateOnly resolvedDate, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawDate))
        {
            resolvedDate = todayIst.AddDays(1);
            return true;
        }

        var trimmed = rawDate.Trim().ToLowerInvariant();
        if (trimmed is "today" or "aaj")
        {
            resolvedDate = todayIst;
            return true;
        }
        if (trimmed is "tomorrow" or "kal" or "tmrw")
        {
            resolvedDate = todayIst.AddDays(1);
            return true;
        }
        if (trimmed is "day after tomorrow" or "parso")
        {
            resolvedDate = todayIst.AddDays(2);
            return true;
        }

        var formats = new[] { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy/MM/dd" };
        if (DateOnly.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            if (parsed < todayIst)
            {
                error = $"Travel date '{parsed:yyyy-MM-dd}' cannot be in the past (today IST is {todayIst:yyyy-MM-dd}).";
                resolvedDate = parsed;
                return false;
            }
            if (parsed > todayIst.AddDays(365))
            {
                error = $"Travel date '{parsed:yyyy-MM-dd}' is too far in the future (maximum 365 days ahead).";
                resolvedDate = parsed;
                return false;
            }
            resolvedDate = parsed;
            return true;
        }

        error = $"Invalid date format '{rawDate}'. Expected YYYY-MM-DD.";
        resolvedDate = todayIst;
        return false;
    }

    public static string GetString(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                return p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString()?.Trim() ?? string.Empty,
                    JsonValueKind.Number => p.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => string.Empty
                };
            }
        }
        return string.Empty;
    }

    public static int? GetInt(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var iv)) return iv;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var dv)) return (int)Math.Round(dv);
                if (p.Value.ValueKind == JsonValueKind.String && int.TryParse(p.Value.GetString(), out var ps)) return ps;
            }
        }
        return null;
    }

    public static decimal? GetDecimal(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDecimal(out var dec)) return dec;
                if (p.Value.ValueKind == JsonValueKind.String && decimal.TryParse(p.Value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var ps)) return ps;
            }
        }
        return null;
    }

    public static double? GetDouble(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var dbl)) return dbl;
                if (p.Value.ValueKind == JsonValueKind.String && double.TryParse(p.Value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var ps)) return ps;
            }
        }
        return null;
    }

    public static bool? GetBool(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.True) return true;
                if (p.Value.ValueKind == JsonValueKind.False) return false;
                if (p.Value.ValueKind == JsonValueKind.String && bool.TryParse(p.Value.GetString(), out var pb)) return pb;
            }
        }
        return null;
    }

    public static List<string> GetStringArray(JsonElement el, string propName)
    {
        var list = new List<string>();
        if (el.ValueKind != JsonValueKind.Object) return list;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in p.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
                    }
                }
            }
        }
        return list;
    }

    public static bool TryParseTimeOfDay(string? rawTime, out TimeSpan timeOfDay)
    {
        timeOfDay = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(rawTime)) return false;

        var trimmed = rawTime.Trim();
        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt))
        {
            timeOfDay = dt.TimeOfDay;
            return true;
        }
        if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var ts))
        {
            timeOfDay = ts;
            return true;
        }
        var amPmMatch = Regex.Match(trimmed, @"^(\d{1,2})(?::(\d{2}))?\s*(am|pm)$", RegexOptions.IgnoreCase);
        if (amPmMatch.Success && int.TryParse(amPmMatch.Groups[1].Value, out var hr))
        {
            var min = amPmMatch.Groups[2].Success ? int.Parse(amPmMatch.Groups[2].Value) : 0;
            var isPm = amPmMatch.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            if (hr == 12) hr = isPm ? 12 : 0;
            else if (isPm) hr += 12;
            if (hr is >= 0 and <= 23 && min is >= 0 and <= 59)
            {
                timeOfDay = new TimeSpan(hr, min, 0);
                return true;
            }
        }
        return false;
    }

    public static bool MatchesDeparturePeriod(string? timeString, string? departurePeriod)
    {
        if (string.IsNullOrWhiteSpace(departurePeriod)) return true;
        if (!TryParseTimeOfDay(timeString, out var t)) return true;

        var h = t.Hours;
        return departurePeriod.Trim().ToLowerInvariant() switch
        {
            "early_morning" or "early morning" => h >= 0 && h < 6,
            "morning" => h >= 5 && h < 12,
            "afternoon" => h >= 12 && h < 17,
            "evening" => h >= 17 && h < 21,
            "night" or "late_night" => h >= 21 || h < 5,
            _ => true
        };
    }

    public static bool MatchesArriveBefore(string? arrivalTimeString, string? arriveBeforeTime)
    {
        if (string.IsNullOrWhiteSpace(arriveBeforeTime)) return true;
        if (!TryParseTimeOfDay(arrivalTimeString, out var arr)) return false;
        if (!TryParseTimeOfDay(arriveBeforeTime, out var cutoff)) return true;
        return arr <= cutoff;
    }

    public static string FormatDuration(int minutes)
    {
        if (minutes <= 0) return string.Empty;
        var h = minutes / 60;
        var m = minutes % 60;
        if (h > 0 && m > 0) return $"{h}h {m}m";
        if (h > 0) return $"{h}h";
        return $"{m}m";
    }

    public static int? ComputeDurationMinutes(string? depStr, string? arrStr)
    {
        if (DateTime.TryParse(depStr, out var dep) && DateTime.TryParse(arrStr, out var arr))
        {
            var diff = (int)Math.Round((arr - dep).TotalMinutes);
            if (diff < 0) diff += 24 * 60;
            return diff > 0 && diff < 48 * 60 ? diff : null;
        }
        return null;
    }

    public static StoredSupplierReferenceDto? ResolveResultReference(
        TravelAssistantSessionDto session,
        string? rawRef,
        string? preferredVertical = null)
    {
        var refs = session.TravelContext.ResultReferences;
        if (refs == null || refs.Count == 0) return null;

        var candidate = rawRef?.Trim();
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            if (refs.TryGetValue(candidate, out var direct))
            {
                return direct;
            }

            // Support natural language ordinal references ("second", "2nd", "2", "first", "cheapest", etc.)
            var vert = (preferredVertical ?? session.ActiveVertical ?? "bus").Trim().ToLowerInvariant();
            var prefix = vert switch
            {
                "flight" => "flt_",
                "hotel" => "htl_",
                _ => "bus_"
            };

            var lower = candidate.ToLowerInvariant();
            int? ordinalIndex = lower switch
            {
                "first" or "1st" or "1" => 1,
                "second" or "2nd" or "2" => 2,
                "third" or "3rd" or "3" => 3,
                "fourth" or "4th" or "4" => 4,
                "fifth" or "5th" or "5" => 5,
                _ => null
            };

            if (ordinalIndex.HasValue && refs.TryGetValue($"{prefix}{ordinalIndex.Value}", out var ordRef))
            {
                return ordRef;
            }

            if (lower.Contains("cheap") || lower.Contains("lowest"))
            {
                return refs.Values
                    .Where(r => string.IsNullOrWhiteSpace(preferredVertical) || string.Equals(r.Vertical, vert, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(r => r.Fare)
                    .FirstOrDefault();
            }

            // Match by display title substring (operator/airline/hotel name)
            var byName = refs.Values
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.DisplayTitle) &&
                                     r.DisplayTitle.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (byName != null) return byName;

            // If an explicit resultRef (e.g. bus_99) or unknown name was provided and not found, do not substitute a random result
            return null;
        }

        if (!string.IsNullOrWhiteSpace(session.SelectedResultRef) &&
            refs.TryGetValue(session.SelectedResultRef, out var selected) &&
            (string.IsNullOrWhiteSpace(preferredVertical) ||
             string.Equals(selected.Vertical, preferredVertical, StringComparison.OrdinalIgnoreCase)))
        {
            return selected;
        }

        return refs.Values.FirstOrDefault(r =>
            string.IsNullOrWhiteSpace(preferredVertical) ||
            string.Equals(r.Vertical, preferredVertical, StringComparison.OrdinalIgnoreCase));
    }

    public static string StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var noTags = Regex.Replace(html, "<[^>]+>", " ");
        var decoded = System.Net.WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    public static string CleanCityName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = Regex.Replace(raw.Trim(), @"\s*\([A-Za-z]{3}\)\s*$", "").Trim();
        trimmed = Regex.Replace(trimmed, @"[^a-zA-Z0-9\s\-\.]", "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(trimmed.ToLowerInvariant());
    }
}
