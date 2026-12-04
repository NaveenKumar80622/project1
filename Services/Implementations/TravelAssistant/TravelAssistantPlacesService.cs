using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant;

/// <summary>
/// Server-side nearby place discovery via OpenStreetMap Nominatim (geocoding) + Overpass (POIs),
/// with optional Google Places API enrichment when GooglePlacesApiKey is configured.
/// </summary>
public class TravelAssistantPlacesService : ITravelAssistantPlacesService
{
    public const string HttpClientName = "TravelAssistantPlaces";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly TravelAssistantSettings _settings;
    private readonly ILogger<TravelAssistantPlacesService> _logger;

    public TravelAssistantPlacesService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<TravelAssistantSettings> settings,
        ILogger<TravelAssistantPlacesService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<TravelAssistantNearbyPlacesResult> DiscoverNearbyPlacesAsync(
        string? destination,
        double? latitude,
        double? longitude,
        string? category,
        int radiusKm,
        CancellationToken cancellationToken = default)
    {
        var clampedRadiusKm = Math.Clamp(radiusKm <= 0 ? 10 : radiusKm, 1, 50);
        var radiusMeters = clampedRadiusKm * 1000;
        var normCategory = NormalizeCategory(category);

        double? centerLat = latitude;
        double? centerLng = longitude;
        var resolvedName = destination?.Trim() ?? string.Empty;

        if (!centerLat.HasValue || !centerLng.HasValue)
        {
            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                return new TravelAssistantNearbyPlacesResult
                {
                    Success = false,
                    Category = normCategory,
                    RadiusKm = clampedRadiusKm,
                    Message = "Please provide a destination city or coordinates to discover nearby places."
                };
            }

            var geo = await GeocodeDestinationAsync(resolvedName, cancellationToken);
            if (geo == null)
            {
                return new TravelAssistantNearbyPlacesResult
                {
                    Success = false,
                    Category = normCategory,
                    RadiusKm = clampedRadiusKm,
                    CenterName = resolvedName,
                    Message = $"Could not find map coordinates for '{resolvedName}'."
                };
            }

            centerLat = geo.Value.Lat;
            centerLng = geo.Value.Lng;
            resolvedName = geo.Value.DisplayName;
        }

        var places = new List<TravelAssistantPlaceItem>();
        var providerUsed = "OpenStreetMap Overpass";

        if (!string.IsNullOrWhiteSpace(_settings.GooglePlacesApiKey))
        {
            var googlePlaces = await QueryGooglePlacesAsync(
                centerLat.Value,
                centerLng.Value,
                radiusMeters,
                normCategory,
                _settings.GooglePlacesApiKey,
                cancellationToken);
            if (googlePlaces.Count > 0)
            {
                places = googlePlaces;
                providerUsed = "Google Places API";
            }
        }

        if (places.Count == 0)
        {
            places = await QueryOverpassPlacesAsync(
                centerLat.Value,
                centerLng.Value,
                radiusMeters,
                normCategory,
                cancellationToken);
            providerUsed = "OpenStreetMap Overpass";
        }

        return new TravelAssistantNearbyPlacesResult
        {
            Success = true,
            Provider = providerUsed,
            CenterName = string.IsNullOrWhiteSpace(resolvedName) ? "Selected Location" : resolvedName,
            CenterLatitude = centerLat,
            CenterLongitude = centerLng,
            RadiusKm = clampedRadiusKm,
            Category = normCategory,
            Places = places
        };
    }

    private async Task<(double Lat, double Lng, string DisplayName)?> GeocodeDestinationAsync(
        string destination,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"ta:geo:{destination.Trim().ToLowerInvariant()}";
        if (_cache.TryGetValue(cacheKey, out (double Lat, double Lng, string DisplayName)? cached) && cached != null)
        {
            return cached;
        }

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            var url = $"https://nominatim.openstreetmap.org/search?format=json&limit=1&q={Uri.EscapeDataString(destination)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "PickNBook-TravelAssistant/2.0 (https://picknbook.in)");
            using var res = await client.SendAsync(req, cancellationToken);
            if (!res.IsSuccessStatusCode) return null;

            var json = await res.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            var first = doc.RootElement[0];
            if (double.TryParse(first.GetProperty("lat").GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
                double.TryParse(first.GetProperty("lon").GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lng))
            {
                var name = first.TryGetProperty("display_name", out var dn) ? (dn.GetString() ?? destination) : destination;
                var shortName = name.Split(',').FirstOrDefault()?.Trim() ?? destination;
                var result = (lat, lng, shortName);
                _cache.Set(cacheKey, result, TimeSpan.FromHours(6));
                return result;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nominatim geocoding failed for {Destination}", destination);
        }

        return null;
    }

    private async Task<List<TravelAssistantPlaceItem>> QueryGooglePlacesAsync(
        double lat,
        double lng,
        int radiusMeters,
        string category,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var places = new List<TravelAssistantPlaceItem>();
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            var googleType = category switch
            {
                "restaurants" => "restaurant",
                "shopping" => "shopping_mall",
                "beaches" => "natural_feature",
                "temples" => "hindu_temple",
                "entertainment" => "amusement_park",
                "adventure" => "park",
                "family" => "zoo",
                _ => "tourist_attraction"
            };

            var latStr = lat.ToString(CultureInfo.InvariantCulture);
            var lngStr = lng.ToString(CultureInfo.InvariantCulture);
            var url = $"https://maps.googleapis.com/maps/api/place/nearbysearch/json?location={latStr},{lngStr}&radius={radiusMeters}&type={Uri.EscapeDataString(googleType)}&key={Uri.EscapeDataString(apiKey)}";

            using var res = await client.GetAsync(url, cancellationToken);
            if (!res.IsSuccessStatusCode) return places;

            var json = await res.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var st) ? st.GetString() : string.Empty;
            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase)) return places;

            if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return places;
            }

            foreach (var item in results.EnumerateArray().Take(12))
            {
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;

                double pLat = lat, pLng = lng;
                if (item.TryGetProperty("geometry", out var gEl) && gEl.TryGetProperty("location", out var locEl))
                {
                    pLat = locEl.TryGetProperty("lat", out var la) ? la.GetDouble() : lat;
                    pLng = locEl.TryGetProperty("lng", out var lo) ? lo.GetDouble() : lng;
                }

                var distKm = Math.Round(ComputeDistanceKm(lat, lng, pLat, pLng), 2);
                double? rating = item.TryGetProperty("rating", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetDouble() : null;
                var vicinity = item.TryGetProperty("vicinity", out var vEl) ? vEl.GetString() : null;
                bool? openNow = item.TryGetProperty("opening_hours", out var ohEl) && ohEl.TryGetProperty("open_now", out var onEl) &&
                                (onEl.ValueKind == JsonValueKind.True || onEl.ValueKind == JsonValueKind.False)
                    ? onEl.GetBoolean()
                    : null;

                places.Add(new TravelAssistantPlaceItem
                {
                    Name = name,
                    Category = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(category),
                    DistanceKm = distKm,
                    DistanceLabel = $"{distKm:0.0} km",
                    Description = vicinity ?? "Point of interest",
                    Rating = rating,
                    OpeningHours = openNow.HasValue ? (openNow.Value ? "Open now" : "Closed now") : null,
                    EstimatedVisitDuration = EstimateVisitDuration(category),
                    Latitude = pLat,
                    Longitude = pLng,
                    NavigationUrl = BuildGoogleMapsDirUrl(pLat, pLng)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Google Places nearby lookup failed");
        }

        return places.OrderBy(p => p.DistanceKm).ToList();
    }

    private async Task<List<TravelAssistantPlaceItem>> QueryOverpassPlacesAsync(
        double lat,
        double lng,
        int radiusMeters,
        string category,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"ta:overpass:{Math.Round(lat, 3)}:{Math.Round(lng, 3)}:{radiusMeters}:{category}";
        if (_cache.TryGetValue(cacheKey, out List<TravelAssistantPlaceItem>? cached) && cached != null)
        {
            return cached;
        }

        var results = new List<TravelAssistantPlaceItem>();
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            var latStr = lat.ToString(CultureInfo.InvariantCulture);
            var lngStr = lng.ToString(CultureInfo.InvariantCulture);

            var tagClauses = category switch
            {
                "restaurants" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[amenity~\"restaurant|cafe|food_court\"][name];",
                "shopping" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[shop~\"mall|department_store|marketplace|souvenir\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[amenity=\"marketplace\"][name];",
                "beaches" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[natural=\"beach\"][name];",
                "temples" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[amenity=\"place_of_worship\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[historic~\"monument|temple|fort|memorial\"][name];",
                "entertainment" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[leisure~\"amusement_arcade|water_park|park|cinema\"][name];",
                "adventure" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[tourism~\"viewpoint|camp_site|alpine_hut\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[sport][name];",
                "family" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[tourism~\"zoo|aquarium|theme_park|museum\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[leisure=\"park\"][name];",
                "attractions" => $"nwr(around:{radiusMeters},{latStr},{lngStr})[tourism~\"attraction|museum|viewpoint|gallery\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[historic~\"monument|fort|castle|palace|memorial\"][name];",
                _ => $"nwr(around:{radiusMeters},{latStr},{lngStr})[tourism~\"attraction|museum|viewpoint|zoo\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[historic~\"monument|fort|temple|palace\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[natural=\"beach\"][name];nwr(around:{radiusMeters},{latStr},{lngStr})[amenity=\"restaurant\"][name];"
            };

            var overpassQuery = $"[out:json][timeout:12];({tagClauses});out center 35;";
            using var content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("data", overpassQuery) });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://overpass-api.de/api/interpreter")
            {
                Content = content
            };
            req.Headers.TryAddWithoutValidation("User-Agent", "PickNBook-TravelAssistant/2.0");

            using var res = await client.SendAsync(req, cancellationToken);
            if (!res.IsSuccessStatusCode) return results;

            var json = await res.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var el in elements.EnumerateArray())
            {
                if (!el.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) continue;
                var name = GetOsmTag(tags, "name")?.Trim();
                if (string.IsNullOrWhiteSpace(name) || !seenNames.Add(name)) continue;

                double pLat = 0, pLng = 0;
                if (el.TryGetProperty("lat", out var la) && el.TryGetProperty("lon", out var lo))
                {
                    pLat = la.GetDouble();
                    pLng = lo.GetDouble();
                }
                else if (el.TryGetProperty("center", out var cEl))
                {
                    pLat = cEl.TryGetProperty("lat", out var cla) ? cla.GetDouble() : 0;
                    pLng = cEl.TryGetProperty("lon", out var clo) ? clo.GetDouble() : 0;
                }
                if (pLat == 0 && pLng == 0) continue;

                var distKm = Math.Round(ComputeDistanceKm(lat, lng, pLat, pLng), 2);
                var subCategory = GetOsmTag(tags, "tourism")
                    ?? GetOsmTag(tags, "historic")
                    ?? GetOsmTag(tags, "natural")
                    ?? GetOsmTag(tags, "amenity")
                    ?? GetOsmTag(tags, "leisure")
                    ?? GetOsmTag(tags, "shop")
                    ?? category;

                var description = GetOsmTag(tags, "description")
                    ?? GetOsmTag(tags, "cuisine")
                    ?? GetOsmTag(tags, "addr:street")
                    ?? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(subCategory.Replace('_', ' '));

                results.Add(new TravelAssistantPlaceItem
                {
                    Name = name,
                    Category = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(subCategory.Replace('_', ' ')),
                    DistanceKm = distKm,
                    DistanceLabel = $"{distKm:0.0} km",
                    Description = description,
                    Rating = null,
                    OpeningHours = GetOsmTag(tags, "opening_hours"),
                    EstimatedVisitDuration = EstimateVisitDuration(subCategory),
                    Latitude = pLat,
                    Longitude = pLng,
                    NavigationUrl = BuildGoogleMapsDirUrl(pLat, pLng)
                });
            }

            results = results.OrderBy(r => r.DistanceKm).Take(12).ToList();
            if (results.Count > 0)
            {
                _cache.Set(cacheKey, results, TimeSpan.FromMinutes(30));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Overpass nearby lookup failed");
        }

        return results;
    }

    private static string BuildGoogleMapsDirUrl(double lat, double lng) =>
        $"https://www.google.com/maps/dir/?api=1&destination={lat.ToString(CultureInfo.InvariantCulture)},{lng.ToString(CultureInfo.InvariantCulture)}";

    private static string? GetOsmTag(JsonElement tags, string key) =>
        tags.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static string NormalizeCategory(string? category)
    {
        var raw = (category ?? "all").Trim().ToLowerInvariant();
        if (raw.Contains("rest") || raw.Contains("food") || raw.Contains("cafe") || raw.Contains("eat")) return "restaurants";
        if (raw.Contains("shop") || raw.Contains("mall") || raw.Contains("market")) return "shopping";
        if (raw.Contains("beach")) return "beaches";
        if (raw.Contains("temple") || raw.Contains("monument") || raw.Contains("fort") || raw.Contains("church") || raw.Contains("worship")) return "temples";
        if (raw.Contains("entertain")) return "entertainment";
        if (raw.Contains("advent") || raw.Contains("trek") || raw.Contains("sport")) return "adventure";
        if (raw.Contains("family") || raw.Contains("kid") || raw.Contains("zoo") || raw.Contains("park")) return "family";
        if (raw.Contains("attract") || raw.Contains("sight") || raw.Contains("museum") || raw.Contains("tour")) return "attractions";
        return "all";
    }

    private static string EstimateVisitDuration(string category) => category switch
    {
        "restaurants" => "45-90 mins",
        "beaches" => "2-3 hours",
        "shopping" => "1-2 hours",
        "temples" => "1-1.5 hours",
        "adventure" => "2-4 hours",
        "family" => "2-3 hours",
        _ => "1-2 hours"
    };

    private static double ComputeDistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return R * c;
    }
}
