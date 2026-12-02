using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
//using Npgsql;
using PickNBook.Api.Data;
using PickNBook.Api.Middleware;
using PickNBook.Api.Models;
using PickNBook.Api.Services;
using PickNBook.Api.Services.Interfaces;
using PickNBook.Api.Services.Implementations;
using System.Text;
using Serilog;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning) // Ignore noisy system logs
    .WriteTo.Console() // Console gets everything
    .WriteTo.Logger(lc => lc
        // Only capture our specific Bus loggers into the file
        .Filter.ByIncludingOnly(evt => 
            evt.Properties.TryGetValue("SourceContext", out var ctx) && 
            (ctx.ToString().Contains("BusRequestLoggingMiddleware") || 
             ctx.ToString().Contains("SrdvBusLoggingHandler")))
        .WriteTo.Async(a => a.File("Logs/bus-api-.txt", rollingInterval: RollingInterval.Day), blockWhenFull: false)
    )
    .WriteTo.Logger(lc => lc
        // Only capture our specific Flight loggers into the file
        .Filter.ByIncludingOnly(evt => 
            evt.Properties.TryGetValue("SourceContext", out var ctx) && 
            (ctx.ToString().Contains("FlightRequestLoggingMiddleware") || 
             ctx.ToString().Contains("SrdvFlightLoggingHandler")))
        .WriteTo.Async(a => a.File("Logs/flight-api-.txt", rollingInterval: RollingInterval.Day), blockWhenFull: false)
    )
    .WriteTo.Logger(lc => lc
        // A dedicated file just for your current testing session so it's easy to find
        .Filter.ByIncludingOnly(evt => 
            evt.Properties.TryGetValue("SourceContext", out var ctx) && 
            (ctx.ToString().Contains("FlightRequestLoggingMiddleware") || 
             ctx.ToString().Contains("SrdvFlightLoggingHandler")))
        .WriteTo.Async(a => a.File("Logs/test-session-logs.txt", rollingInterval: RollingInterval.Infinite), blockWhenFull: false)
    )
    .WriteTo.Logger(lc => lc
        // Only capture our specific Hotel loggers into the file
        .Filter.ByIncludingOnly(evt => 
            evt.Properties.TryGetValue("SourceContext", out var ctx) && 
            (ctx.ToString().Contains("HotelRequestLoggingMiddleware") || 
             ctx.ToString().Contains("SrdvHotelLoggingHandler")))
        .WriteTo.Async(a => a.File("Logs/hotel-api-.txt", rollingInterval: RollingInterval.Day), blockWhenFull: false)
    )
    .WriteTo.Logger(lc =>
        // Dedicated SMS OTP log file â€” clean, shareable, no noise
        lc.Filter.ByIncludingOnly(evt =>
            evt.Properties.TryGetValue("SourceContext", out var ctx) &&
            (ctx.ToString().Contains("SmsOtpRequestLoggingMiddleware") ||
             ctx.ToString().Contains("PointerItLoggingHandler")))
        .WriteTo.Async(a => a.File("Logs/sms-api-.txt", rollingInterval: RollingInterval.Day), blockWhenFull: false)
    )
    .CreateLogger();

builder.Host.UseSerilog();

// ---------------- SERVICES ----------------
builder.Services.Configure<PickNBook.Api.Models.Config.SrdvSettings>(
    builder.Configuration.GetSection("Srdv"));

builder.Services.Configure<CashfreeSettings>(
    builder.Configuration.GetSection("Cashfree"));

builder.Services.Configure<PickNBook.Api.Models.Config.PayloadLoggingOptions>(
builder.Services.Configure<PickNBook.Api.Models.Config.PayloadLoggingOptions>(
    builder.Configuration.GetSection(PickNBook.Api.Models.Config.PayloadLoggingOptions.SectionName));

builder.Services.Configure<PickNBook.Api.Models.Config.ChatbotSettings>(
    builder.Configuration.GetSection(PickNBook.Api.Models.Config.ChatbotSettings.SectionName));
builder.Services.AddSingleton<IChatbotKnowledgeProvider, ChatbotKnowledgeProvider>();
builder.Services.AddHttpClient<IChatbotService, ChatbotService>();

var chatbotPerMinute = Math.Clamp(builder.Configuration.GetValue<int>("Chatbot:RateLimitPerMinute", 12), 3, 120);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            "{\"success\":false,\"code\":\"CHATBOT_RATE_LIMIT\",\"message\":\"You have sent too many chat messages. Please wait a moment and try again.\"}",
            token);
    };
    options.AddPolicy("ChatbotPolicy", httpContext =>
    {
        var userId = httpContext.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                     ?? httpContext.User?.FindFirst("sub")?.Value;
        var guestId = httpContext.Request.Headers["X-Guest-Id"].FirstOrDefault();
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var partitionKey = !string.IsNullOrWhiteSpace(userId)
            ? $"user:{userId}"
            : (!string.IsNullOrWhiteSpace(guestId) ? $"guest:{guestId}" : $"ip:{ip}");

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = chatbotPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });
});

builder.Services.AddHttpClient<ICashfreeService, CashfreeService>();
builder.Services.AddScoped<IPaymentService, PaymentService>();
builder.Services.AddScoped<IBookingOrchestratorService, BookingOrchestratorService>();
builder.Services.AddScoped<ICancellationRefundCalculator, CancellationRefundCalculator>();

builder.Services.AddTransient<PickNBook.Api.Infrastructure.Logging.SrdvFlightLoggingHandler>();
builder.Services.AddHttpClient<ISrdvFlightService, SrdvFlightService>(client =>
{
    client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate");
})
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    .AddHttpMessageHandler<PickNBook.Api.Infrastructure.Logging.SrdvFlightLoggingHandler>();

builder.Services.AddTransient<PickNBook.Api.Infrastructure.Logging.SrdvHotelLoggingHandler>();
builder.Services.AddHttpClient<IHotelService, SrdvHotelService>(client =>
{
    client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate");
})
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    .AddHttpMessageHandler<PickNBook.Api.Infrastructure.Logging.SrdvHotelLoggingHandler>();

builder.Services.AddTransient<PickNBook.Api.Infrastructure.Logging.SrdvBusLoggingHandler>();
builder.Services.AddHttpClient<ISrdvBusService, SrdvBusService>(client =>
{
    client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate");
})
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    .AddHttpMessageHandler<PickNBook.Api.Infrastructure.Logging.SrdvBusLoggingHandler>();

builder.Services.AddSingleton<HotelCityCacheService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<HotelCityCacheService>());

builder.Services.AddSingleton<BusCityCacheService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<BusCityCacheService>());

builder.Services.AddHttpClient("TicketEmailApi", client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
});

builder.Services.AddHttpClient<IGeoIpService, GeoIpService>();

builder.Services.AddScoped<IBookingNotificationService, BookingNotificationService>();

builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddScoped<IFlightAnalyticsService, FlightAnalyticsService>();
builder.Services.AddScoped<IFeaturedOffersService, FeaturedOffersService>();

// SRDV Master Data Ingestion & Optimized Places Service
builder.Services.Configure<PickNBook.Api.Models.Config.SrdvMasterDataSettings>(
    builder.Configuration.GetSection("SrdvMasterData"));
builder.Services.AddHttpClient<PickNBook.Api.Services.Interfaces.ISrdvMasterDataDownloader, PickNBook.Api.Services.Implementations.SrdvMasterDataDownloader>();
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.ISrdvSqlDumpParser, PickNBook.Api.Services.Implementations.SrdvSqlDumpParser>();
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.ISrdvMasterDataImporter, PickNBook.Api.Services.Implementations.SrdvMasterDataImporter>();
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.IPlacesService, PickNBook.Api.Services.Implementations.PlacesService>();
builder.Services.AddHostedService<PickNBook.Api.Services.Implementations.PlacesCachePrewarmService>();
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.IAirlineLookupService, PickNBook.Api.Services.Implementations.AirlineLookupService>();
// Email Settings
builder.Services.Configure<EmailSettings>(
    builder.Configuration.GetSection("EmailSettings"));
builder.Services.Configure<WhatsAppSettings>(
    builder.Configuration.GetSection("WhatsAppSettings"));
builder.Services.Configure<SmsSettings>(
    builder.Configuration.GetSection("SmsSettings"));
builder.Services.Configure<PickNBook.Api.Models.Config.RefundPolicyOptions>(
    builder.Configuration.GetSection("RefundPolicy"));

builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<PickNBook.Api.Services.Notifications.Interfaces.IEmailProvider, EmailService>();
builder.Services.AddScoped<IEmailTemplateService, EmailTemplateService>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.EmailReminderHostedService>();
builder.Services.AddHttpClient<IWhatsAppService, WhatsAppService>();
builder.Services.AddHttpClient<ISmsService, SmsService>();

// Centralized Notification Architecture DI
builder.Services.Configure<PickNBook.Api.Models.Config.PointerItSmsSettings>(
    builder.Configuration.GetSection("PointerItSms"));
builder.Services.Configure<PickNBook.Api.Models.Config.NotificationRoutingSettings>(
    builder.Configuration.GetSection("NotificationRouting"));

builder.Services.AddScoped<PickNBook.Api.Services.Notifications.Interfaces.INotificationService, PickNBook.Api.Services.Notifications.Implementations.NotificationService>();
builder.Services.AddScoped<PickNBook.Api.Services.Notifications.Interfaces.IOtpService, PickNBook.Api.Services.Notifications.Implementations.OtpService>();
builder.Services.AddSingleton<PickNBook.Api.Services.Notifications.Interfaces.ISmsProvider, PickNBook.Api.Services.Notifications.Providers.MockSmsProvider>();
builder.Services.AddTransient<PickNBook.Api.Infrastructure.Logging.PointerItLoggingHandler>();
builder.Services.AddHttpClient(nameof(PickNBook.Api.Services.Notifications.Providers.PointerItSmsProvider))
    .RemoveAllLoggers()
    .AddHttpMessageHandler<PickNBook.Api.Infrastructure.Logging.PointerItLoggingHandler>();
builder.Services.AddSingleton<PickNBook.Api.Services.Notifications.Interfaces.ISmsProvider, PickNBook.Api.Services.Notifications.Providers.PointerItSmsProvider>();
builder.Services.AddSingleton<PickNBook.Api.Services.Notifications.Interfaces.IWhatsAppProvider, PickNBook.Api.Services.Notifications.Providers.MockWhatsAppProvider>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.NotificationOutboxWorker>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.DailyAdminSummaryHostedService>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.SrdvBusWalletMonitorHostedService>();

// Centralized SRDV Wallet Monitoring & Alerting DI
builder.Services.Configure<PickNBook.Api.Models.Config.SrdvWalletMonitoringSettings>(
    builder.Configuration.GetSection("SrdvWalletMonitoring"));
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.ISrdvWalletAlertService, PickNBook.Api.Services.Implementations.SrdvWalletAlertService>();

// In-App Bell Notification Service DI
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.IInAppNotificationService, PickNBook.Api.Services.Implementations.InAppNotificationService>();
builder.Services.AddScoped<PickNBook.Api.Services.Interfaces.IDailyAdminSummaryService, PickNBook.Api.Services.Implementations.DailyAdminSummaryService>();

builder.Services.AddScoped<IExclusiveOfferSubscriptionService, ExclusiveOfferSubscriptionService>();
builder.Services.AddScoped<ITicketPdfService, TicketPdfService>();
builder.Services.AddScoped<ITicketEmailService, TicketEmailService>();
builder.Services.AddScoped<IBookingHistoryService, BookingHistoryService>();
builder.Services.AddScoped< IAdminFeaturedOffersService, AdminFeaturedOffersService>();
builder.Services.AddScoped<
    IBusPromotionEngineService,
    BusPromotionEngineService>();
builder.Services.AddScoped<IBusCouponContextBuilder, BusCouponContextBuilder>();
builder.Services.AddScoped<IFlightMarkupService, FlightMarkupService>();
builder.Services.AddScoped<IHotelMarkupService, HotelMarkupService>();
builder.Services.AddScoped<IFlightPromotionEngine, FlightPromotionEngine>();
builder.Services.AddScoped<IFlightPricingService, FlightPricingService>();
builder.Services.AddScoped<IUserBookingHistoryService, UserBookingHistoryService>();
builder.Services.AddScoped<IAgentWalletService, AgentWalletService>();
builder.Services.AddScoped<IWalletService, WalletService>();
builder.Services.AddScoped<IAdminWalletQueryService, AdminWalletQueryService>();
builder.Services.AddScoped<IWalletReservationService, WalletReservationService>();
builder.Services.AddScoped<IHybridRefundSplitStrategy, ProportionalHybridRefundSplitStrategy>();
builder.Services.AddScoped<IRefundRouterService, RefundRouterService>();
builder.Services.AddScoped<IPasskeyService, PasskeyService>();
builder.Services.AddFido2(builder.Configuration.GetSection("Fido2"));
// JWT Service
builder.Services.AddScoped<IJwtService, JwtService>();
builder.Services.AddScoped<IAboutUsService, AboutUsService>();
builder.Services.AddScoped<IFileStorageService, LocalFileStorageService>();
builder.Services.AddScoped<IBlogsService, BlogsService>();
builder.Services.AddScoped<Microsoft.AspNetCore.Identity.IPasswordHasher<User>, Microsoft.AspNetCore.Identity.PasswordHasher<User>>();
builder.Services.AddSingleton<IBackgroundJobQueue, BackgroundJobQueue>();
builder.Services.AddHostedService<BackgroundJobExecutor>();
builder.Services.AddScoped<ISecurityService, SecurityService>();
builder.Services.AddHostedService<SecurityNotificationHostedService>();
builder.Services.AddScoped<ISecurityCounterService, SecurityCounterService>();
builder.Services.AddHostedService<SecurityBackgroundService>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.HotelCacheWarmerHostedService>();
builder.Services.AddHostedService<PickNBook.Api.Services.Background.FulfillmentRecoveryWorker>();

// Database



var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("DefaultConnection is not configured.");

// Serverless Postgres can close idle sockets; keepalive + retries prevents transient failures.


var serverVersion = new MySqlServerVersion(new Version(8, 0, 35));
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseMySql(
        connectionString,
        serverVersion,
        mysqlOptions =>
        {
            mysqlOptions.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorNumbersToAdd: null);
        }
    ));


// ---------------- CORS CONFIG ----------------

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? Array.Empty<string>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
        else
        {
            policy.SetIsOriginAllowed(origin => new Uri(origin).Host == "localhost")
                  .AllowAnyHeader()
                  .AllowAnyMethod();
        }
    });
});

// ---------------- JWT AUTH ----------------
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;


})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = false,
        RequireExpirationTime = false,
        ValidateIssuerSigningKey = true,

        ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidAudience = builder.Configuration["Jwt:Audience"],

        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Secret"]!))
    };
});

builder.Services.AddControllers(options =>
{
    options.Filters.Add<PickNBook.Api.Filters.InjectClientIpAttribute>();
})
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });
builder.Services.AddOutputCache();

// ---------------- SWAGGER + JWT BUTTON ----------------
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter JWT token like this: Bearer {your token}"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });

    // Include XML comments for Swagger descriptions and examples
    var xmlFilename = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFilename);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }

    // Render CheckInDate/CheckOutDate as date pickers in Swagger UI
    options.SchemaFilter<PickNBook.Api.Models.Config.DateFormatSchemaFilter>();

    // Safety net: if any two actions share the same HTTP method + path, pick the first one
    // instead of crashing Swagger with a 500 SwaggerGeneratorException.
    options.ResolveConflictingActions(apiDescriptions => apiDescriptions.First());
});

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
});

app.UseMiddleware<GlobalExceptionHandlingMiddleware>();
app.UseMiddleware<RequestProfilingMiddleware>();

// Custom Bus User Flow Logging Middleware
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/BusBookings", StringComparison.OrdinalIgnoreCase), appBuilder =>
{
    appBuilder.UseMiddleware<PickNBook.Api.Middleware.BusRequestLoggingMiddleware>();
});

// Custom Flight User Flow Logging Middleware
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/flight", StringComparison.OrdinalIgnoreCase), appBuilder =>
{
    appBuilder.UseMiddleware<PickNBook.Api.Middleware.FlightRequestLoggingMiddleware>();
});

// Custom Hotel User Flow Logging Middleware
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/hotels", StringComparison.OrdinalIgnoreCase), appBuilder =>
{
    appBuilder.UseMiddleware<PickNBook.Api.Middleware.HotelRequestLoggingMiddleware>();
});

// SMS OTP Logging Middleware â€” captures clean T1/T4 log for /api/Auth/send-login-otp
app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/Auth/send-login-otp", StringComparison.OrdinalIgnoreCase), appBuilder =>
{
    appBuilder.UseMiddleware<PickNBook.Api.Middleware.SmsOtpRequestLoggingMiddleware>();
});


// ---------------- MIDDLEWARE ----------------

// Enable Swagger in all environments
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "PickNBook API v1");
    c.RoutePrefix = "swagger";
    c.ConfigObject.AdditionalItems.Add("syntaxHighlight", false);
    c.DefaultModelsExpandDepth(-1);
    c.DocExpansion(Swashbuckle.AspNetCore.SwaggerUI.DocExpansion.None);
});

using (var initScope = app.Services.CreateScope())
{
    try
    {
        var initDb = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
        initDb.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS hotel_destination_stats (
                Id INT AUTO_INCREMENT PRIMARY KEY,
                CityName VARCHAR(150) NOT NULL,
                CityId BIGINT NULL,
                FeaturedHotelName VARCHAR(255) NULL,
                StartingPrice DECIMAL(18,2) NULL,
                ImageUrl TEXT NULL,
                SearchCount BIGINT NOT NULL DEFAULT 0,
                BookingCount BIGINT NOT NULL DEFAULT 0,
                LastSearchedAtUtc DATETIME NULL,
                LastBookedAtUtc DATETIME NULL,
                UNIQUE KEY UQ_hotel_destination_stats_CityName (CityName)
            );
        ");
    }
    catch (Exception initEx)
    {
        app.Logger.LogWarning(initEx, "Table hotel_destination_stats initialization notice.");
    }
}

var shouldSeed = builder.Configuration.GetValue<bool>("SeedDatabase", false);
if (shouldSeed)
{
    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        const int maxSeedAttempts = 3;
        for (var attempt = 1; attempt <= maxSeedAttempts; attempt++)
        {
            try
            {
                await DbSeeder.SeedAsync(dbContext);
                break;
            }
            catch (Exception) when (attempt < maxSeedAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }
        }
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Enable CORS (Must be before UseStaticFiles)
app.UseCors("AllowFrontend");

// ðŸ”¥ VERY IMPORTANT (Added this line only)
app.UseStaticFiles();

app.UseOutputCache();

app.UseMiddleware<RealClientIpResolverMiddleware>();
app.UseMiddleware<HealthCheckFilterMiddleware>();
app.UseMiddleware<SuperAdminEmergencyRecoveryMiddleware>();

app.UseAuthentication();

app.UseMiddleware<AccountSessionStatusMiddleware>();
app.UseMiddleware<CentralSecurityMiddleware>();

app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();

// === ONE-TIME DB SCHEMA FIX (remove after first successful run) ===
using (var scope = app.Services.CreateScope())
{
    var dbCtx = scope.ServiceProvider.GetRequiredService<PickNBook.Api.Data.AppDbContext>();
    var alterStatements = new[]
    {
        "ALTER TABLE `place_search_stats` ADD COLUMN `CityCode` varchar(50) NULL;",
        "ALTER TABLE `place_search_stats` ADD COLUMN `LastSelectedAtUtc` datetime(6) NULL;",
        "CREATE TABLE IF NOT EXISTS `user_passkeys` (`Id` INT NOT NULL AUTO_INCREMENT, `UserId` INT NOT NULL, `CredentialId` VARBINARY(255) NOT NULL, `PublicKey` LONGBLOB NOT NULL, `UserHandle` VARBINARY(64) NULL, `SignatureCounter` INT UNSIGNED NOT NULL DEFAULT 0, `CredType` VARCHAR(50) NOT NULL DEFAULT 'public-key', `AaGuid` CHAR(36) NULL, `DeviceName` VARCHAR(100) NULL, `CreatedAtUtc` DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6), `LastUsedAtUtc` DATETIME(6) NULL, PRIMARY KEY (`Id`), UNIQUE KEY `IX_user_passkeys_CredentialId` (`CredentialId`), KEY `IX_user_passkeys_UserId` (`UserId`), CONSTRAINT `FK_user_passkeys_Users_UserId` FOREIGN KEY (`UserId`) REFERENCES `Users` (`Id`) ON DELETE CASCADE) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;",
        "CREATE OR REPLACE VIEW `UserPasskeys` AS SELECT * FROM `user_passkeys`;",
        "ALTER TABLE `hotel_blocked_prices` ADD COLUMN `CancellationPolicyJson` LONGTEXT NULL;",
        "ALTER TABLE `hotel_blocked_prices` ADD COLUMN `LastCancellationDate` DATETIME(6) NULL;"
    };
    foreach (var sql in alterStatements)
    {
        try { dbCtx.Database.ExecuteSqlRaw(sql); }
        catch { /* column/view already exists or handled - ignore */ }
    }
}

app.Run();

