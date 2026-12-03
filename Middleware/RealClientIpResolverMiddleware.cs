using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;

namespace PickNBook.Api.Middleware
{
    public class RealClientIpResolverMiddleware
    {
        private readonly RequestDelegate _next;

        public RealClientIpResolverMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // Rely strictly on RemoteIpAddress populated by UseForwardedHeaders()
            // so untrusted client-supplied X-Forwarded-For / CF-Connecting-IP headers cannot be spoofed.
            var ipAddress = context.Connection.RemoteIpAddress?.ToString();

            if (!string.IsNullOrEmpty(ipAddress))
            {
                context.Items["RealIpAddress"] = ipAddress;
            }

            await _next(context);
        }
    }
}
