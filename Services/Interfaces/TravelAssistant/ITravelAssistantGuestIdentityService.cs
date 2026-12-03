namespace PickNBook.Api.Services.Interfaces.TravelAssistant;

public interface ITravelAssistantGuestIdentityService
{
    /// <summary>
    /// Validates a server-signed guest token. Returns the verified guest ID if valid, otherwise null.
    /// </summary>
    string? ValidateGuestToken(string? token);

    /// <summary>
    /// Generates a fresh CSPRNG guest ID and its server-signed token.
    /// </summary>
    (string GuestId, string SignedToken) IssueGuestIdentity();
}
