using System;
using System.Text.Json;

namespace PickNBook.Api.Helpers
{
    /// <summary>
    /// Shared helper for extracting flight SSR (Baggage/Seat/Meal) charges from SRDV payloads
    /// and calculating supplier-accurate flight profit.
    /// </summary>
    public static class FlightSsrHelper
    {
        public static decimal ExtractSsrAmountFromSrdvJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("{"))
                return 0m;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var resp = TryGetPropertyCI(root, "Response", out var rNode) ? rNode : root;

                decimal fareLevelSsr = 0m;
                JsonElement fareEl = default;
                if (TryGetPropertyCI(resp, "FlightItinerary", out var fi) && TryGetPropertyCI(fi, "Fare", out var itinFare))
                    fareEl = itinFare;
                else if (TryGetPropertyCI(resp, "Fare", out var directFare))
                    fareEl = directFare;
                else if (TryGetPropertyCI(resp, "Price", out var directPrice))
                    fareEl = directPrice;

                if (fareEl.ValueKind == JsonValueKind.Object)
                {
                    decimal itemizedSsr =
                        ReadDecimalProp(fareEl, "TotalBaggageCharges") +
                        ReadDecimalProp(fareEl, "TotalMealCharges") +
                        ReadDecimalProp(fareEl, "TotalSeatCharges");
                    decimal totalSpecialSsr = ReadDecimalProp(fareEl, "TotalSpecialServiceCharges");
                    // TotalSpecialServiceCharges in SRDV is the aggregate of Baggage + Meal + Seat; do not add it on top of itemized totals.
                    fareLevelSsr = itemizedSsr > 0m ? Math.Max(itemizedSsr, totalSpecialSsr) : totalSpecialSsr;
                }

                decimal paxLevelSsr = 0m;
                JsonElement paxArray = default;
                if (TryGetPropertyCI(resp, "FlightItinerary", out var fiPax) && TryGetPropertyCI(fiPax, "Passenger", out var itinPax))
                    paxArray = itinPax;
                else if (TryGetPropertyCI(resp, "Passenger", out var directPax))
                    paxArray = directPax;
                else if (TryGetPropertyCI(resp, "Passengers", out var directPaxes))
                    paxArray = directPaxes;

                if (paxArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in paxArray.EnumerateArray())
                    {
                        paxLevelSsr += SumArrayPrices(p, "Baggage", "Price");
                        paxLevelSsr += SumArrayPrices(p, "MealDynamic", "Price");
                        if (!TryGetPropertyCI(p, "MealDynamic", out _))
                            paxLevelSsr += SumArrayPrices(p, "Meal", "Price");

                        var seatSum = SumArrayPrices(p, "SeatDynamic", "Amount", "Price");
                        if (seatSum == 0m)
                            seatSum = SumArrayPrices(p, "Seat", "Amount", "Price");
                        paxLevelSsr += seatSum;
                    }
                }

                if (paxLevelSsr > 0m && (fareLevelSsr == 0m || Math.Abs(paxLevelSsr - fareLevelSsr) > 0.5m))
                    return paxLevelSsr;

                return fareLevelSsr;
            }
            catch
            {
                return 0m;
            }
        }

        public static decimal ExtractSsrAmountFromSnapshot(string? pricingSnapshotJson)
        {
            if (string.IsNullOrWhiteSpace(pricingSnapshotJson) || !pricingSnapshotJson.TrimStart().StartsWith("{"))
                return 0m;

            try
            {
                using var doc = JsonDocument.Parse(pricingSnapshotJson);
                return ReadDecimalProp(doc.RootElement, "SsrAmount");
            }
            catch
            {
                return 0m;
            }
        }

        public static decimal CalculateProfit(decimal customerFare, decimal storedNetFare, decimal totalPriceInr, decimal ssrAmount, decimal convenienceFee)
        {
            var netFare = storedNetFare > 0m ? storedNetFare : totalPriceInr;
            // NetFareInr stores OfferedFare (excluding SSR), whereas CustomerFareInr includes SSR.
            // Only add ssrAmount to supplier cost when netFare came from storedNetFare (not totalPriceInr fallback).
            var supplierCost = storedNetFare > 0m ? (netFare + ssrAmount) : netFare;
            return (customerFare - supplierCost) + convenienceFee;
        }

        private static decimal SumArrayPrices(JsonElement parent, string arrayName, params string[] pricePropNames)
        {
            if (!TryGetPropertyCI(parent, arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array)
                return 0m;

            decimal sum = 0m;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in pricePropNames)
                {
                    var val = ReadDecimalProp(item, prop);
                    if (val > 0m)
                    {
                        sum += val;
                        break;
                    }
                }
            }
            return sum;
        }

        private static decimal ReadDecimalProp(JsonElement obj, string propName)
        {
            if (TryGetPropertyCI(obj, propName, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                    return d;
                if (el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString(), out var parsed))
                    return parsed;
            }
            return 0m;
        }

        private static bool TryGetPropertyCI(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty(name, out value))
                    return true;
                foreach (var prop in element.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }
            value = default;
            return false;
        }
    }
}
