using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using PickNBook.Api.Models.Config;
using PickNBook.Api.Services.Interfaces.TravelAssistant;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.AI;

/// <summary>
/// Issues and verifies HMAC-SHA256 signed guest tokens for Travel Assistant V2.
/// Prevents client-controlled X-Guest-Id session fixation, impersonation, and shared IP collisions.
/// </summary>
public class TravelAssistantGuestIdentityService : ITravelAssistantGuestIdentityService
{
    private static readonly Regex ValidGuestIdRegex = new(@"^tag_[a-f0-9]{32}$", RegexOptions.Compiled);
    private static readonly TimeSpan GuestTokenLifetime = TimeSpan.FromDays(7);
    private readonly byte[] _hmacKey;

    public TravelAssistantGuestIdentityService(
        IOptions<TravelAssistantSettings> settings,
        IConfiguration configuration)
    {
        var rawSecret = settings.Value.GuestTokenSecret;
        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            rawSecret = configuration["Jwt:Secret"];
        }

        if (!string.IsNullOrWhiteSpace(rawSecret) &&
            !rawSecret.Contains("REPLACE_WITH", StringComparison.OrdinalIgnoreCase) &&
            rawSecret.Trim().Length >= 16)
        {
            _hmacKey = SHA256.HashData(Encoding.UTF8.GetBytes($"pnb-ta-guest-v1:{rawSecret.Trim()}"));
        }
        else
        {
            // Ephemeral per-process CSPRNG key when no secret is configured (e.g., isolated unit tests)
            _hmacKey = RandomNumberGenerator.GetBytes(32);
        }
    }

    public (string GuestId, string SignedToken) IssueGuestIdentity()
    {
        var guestId = $"tag_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = $"g1.{guestId}.{issuedAt}";
        var sig = ComputeSignature(payload);
        return (guestId, $"{payload}.{sig}");
    }

    public string? ValidateGuestToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var trimmed = token.Trim();
        if (trimmed.Length > 200) return null;

        var parts = trimmed.Split('.');
        if (parts.Length != 4 || parts[0] != "g1") return null;

        var guestId = parts[1];
        if (!ValidGuestIdRegex.IsMatch(guestId)) return null;
        if (!long.TryParse(parts[2], out var issuedSec)) return null;

        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(issuedSec);
        var now = DateTimeOffset.UtcNow;
        if (issuedAt > now.AddMinutes(5) || now - issuedAt > GuestTokenLifetime)
        {
            return null;
        }

        var payload = $"{parts[0]}.{parts[1]}.{parts[2]}";
        var expectedSig = ComputeSignature(payload);

        var actualBytes = Encoding.ASCII.GetBytes(parts[3]);
        var expectedBytes = Encoding.ASCII.GetBytes(expectedSig);
        if (actualBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return null;
        }

        return guestId;
    }

    private string ComputeSignature(string payload)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return WebEncoders.Base64UrlEncode(mac);
    }
}
