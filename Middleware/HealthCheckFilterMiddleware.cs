using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using PickNBook.Api.Data;

namespace PickNBook.Api.Middleware
{
    public class HealthCheckFilterMiddleware
    {
        private readonly RequestDelegate _next;

        public HealthCheckFilterMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (context.Request.Path.StartsWithSegments("/api/health", StringComparison.OrdinalIgnoreCase))
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                probeCts.CancelAfter(TimeSpan.FromSeconds(3));

                var dbStatus = "NOT_CONFIGURED";
                var db = context.RequestServices.GetService<AppDbContext>();
                if (db != null)
                {
                    try
                    {
                        dbStatus = await db.Database.CanConnectAsync(probeCts.Token) ? "CONNECTED" : "DISCONNECTED";
                    }
                    catch
                    {
                        dbStatus = "DISCONNECTED";
                    }
                }

                var redisStatus = "NOT_CONFIGURED";
                var cacheMode = "MEMORY_CACHE_FALLBACK";
                var distributedCache = context.RequestServices.GetService<IDistributedCache>();
                if (distributedCache != null &&
                    !distributedCache.GetType().Name.Contains("Memory", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await distributedCache.GetAsync("__pnb_health_ping", probeCts.Token);
                        redisStatus = "CONNECTED";
                        cacheMode = "REDIS_DISTRIBUTED";
                    }
                    catch
                    {
                        redisStatus = "DISCONNECTED";
                        cacheMode = "MEMORY_CACHE_FALLBACK";
                    }
                }

                context.Response.StatusCode = dbStatus == "CONNECTED" ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json";

                var response = new
                {
                    success = dbStatus == "CONNECTED",
                    status = dbStatus == "CONNECTED" ? "UP" : "DEGRADED",
                    timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    database = dbStatus,
                    redis = redisStatus,
                    cacheFallback = cacheMode
                };

                await context.Response.WriteAsync(JsonSerializer.Serialize(response));
                return;
            }

            await _next(context);
        }
    }
}
