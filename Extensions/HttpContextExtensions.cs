using Microsoft.AspNetCore.Http;

namespace PickNBook.Api.Extensions
{
    public static class HttpContextExtensions
    {
        public static string GetClientIpAddress(this HttpContext context)
        {
            if (context == null) return "127.0.0.1";

            // Use only RemoteIpAddress populated by UseForwardedHeaders() from configured trusted proxies
            return context.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        }
    }
}
