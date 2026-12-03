using Microsoft.IdentityModel.Tokens;
using PickNBook.Api.Models;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace PickNBook.Api.Services
{
    public class JwtService : IJwtService
    {
        private readonly IConfiguration _config;

        public JwtService(IConfiguration config)
        {
            _config = config;
        }

        public string GenerateToken(User user, string? role = null)
        {
            var resolvedRole = string.IsNullOrWhiteSpace(role) ? user.Role : role;

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Email, user.Email)
            };

            if (!string.IsNullOrWhiteSpace(resolvedRole))
            {
                claims.Add(new Claim(ClaimTypes.Role, resolvedRole));
            }

            var secret = _config["Jwt:Secret"];
            if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
            {
                throw new InvalidOperationException("Jwt:Secret must be configured and at least 32 characters long.");
            }

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var isPrivileged = !string.IsNullOrWhiteSpace(resolvedRole) &&
                               (AuthRoles.IsAdminScope(resolvedRole) ||
                                string.Equals(resolvedRole, AuthRoles.Agent, StringComparison.OrdinalIgnoreCase));

            var defaultMinutes = isPrivileged ? 480 : 1440;
            var configKey = isPrivileged ? "Jwt:AdminExpiryMinutes" : "Jwt:ExpiryMinutes";
            var expiryMinutes = Math.Clamp(_config.GetValue<int>(configKey, defaultMinutes), 5, 43200);
            var now = DateTime.UtcNow;

            var token = new JwtSecurityToken(
                issuer: _config["Jwt:Issuer"],
                audience: _config["Jwt:Audience"],
                claims: claims,
                notBefore: now.AddSeconds(-5),
                expires: now.AddMinutes(expiryMinutes),
                signingCredentials: creds
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
