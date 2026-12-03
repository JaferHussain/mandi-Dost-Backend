using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MandiDost.Api.Auth;
using MandiDost.Api.Common;
using MandiDost.Api.Data;
using MandiDost.Api.Middleware;
using MandiDost.Api.Services;
using MandiDost.Api.Services.Voice;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace MandiDost.Api.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration config)
    {
        // Each environment has its own connection string: appsettings.Development.json (local PC) and
        // appsettings.Production.json (live server). The live password is never in the repo: on the server,
        // either replace Password=PUT_DATABASE_PASSWORD_HERE in that file, or set Database__Password in
        // web.config (that one wins).
        var cs = config.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException(
                "ConnectionStrings:Default is not set. Put it in appsettings.{Environment}.json or set ConnectionStrings__Default.");

        var password = config["Database:Password"];
        if (!string.IsNullOrEmpty(password) && !password.StartsWith("PUT_", StringComparison.Ordinal))
            cs = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs) { Password = password }.ConnectionString;
        if (cs.Contains("PUT_DATABASE_PASSWORD_HERE", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The database password is not set. Replace PUT_DATABASE_PASSWORD_HERE in appsettings.Production.json, or set Database__Password in web.config.");

        // The database can be on another server over the internet: ride out short network drops
        // (Wi-Fi reconnecting, a DNS hiccup) by retrying up to 5 times over ~15 seconds before failing.
        services.AddDbContext<AppDbContext>(o => o.UseSqlServer(cs, sql => sql.EnableRetryOnFailure(
            maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null)));
        return services;
    }

    public static IServiceCollection AddJwtAuth(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<JwtOptions>().Bind(config.GetSection(JwtOptions.Section)).ValidateDataAnnotations().ValidateOnStart();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((o, jwt) =>
            {
                var opt = jwt.Value;
                o.MapInboundClaims = false; // keep "sub" and "role" as-is
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = opt.Issuer,
                    ValidAudience = opt.Audience,
                    IssuerSigningKey = TokenService.SigningKey(opt),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = AuthConstants.NameClaim,
                    RoleClaimType = AuthConstants.RoleClaim,
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthConstants.AdminPolicy, p => p.RequireRole("Admin", "Moderator"));
        return services;
    }

    public static IServiceCollection AddAppServices(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddSingleton<ITokenService, TokenService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IReferenceDataService, ReferenceDataService>();
        services.AddScoped<IListingService, ListingService>();
        services.AddScoped<IBusinessService, BusinessService>();
        services.AddScoped<IPurchaseRequestService, PurchaseRequestService>();
        services.AddScoped<IBlockService, BlockService>();
        services.AddScoped<IChatService, ChatService>();
        services.AddScoped<ICommunityService, CommunityService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<IVoiceService, VoiceService>();
        services.AddSingleton<IMediaStorage, LocalMediaStorage>();
        services.AddMemoryCache();
        services.AddOptions<VoiceOptions>().BindConfiguration(VoiceOptions.Section);
        // SMS one-time codes (verify number, forgot password)
        services.AddOptions<Services.Sms.SmsOptions>().BindConfiguration(Services.Sms.SmsOptions.Section);
        services.AddHttpClient<Services.Sms.ISmsSender, Services.Sms.HttpSmsSender>(c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<Services.Sms.IOtpService, Services.Sms.OtpService>(); // codes live in the shared memory cache
        // Free number verification: the person sends the code to our WhatsApp business number
        services.AddOptions<Services.WhatsApp.WhatsAppOptions>().BindConfiguration(Services.WhatsApp.WhatsAppOptions.Section);
        services.AddScoped<Services.WhatsApp.IWhatsAppVerification, Services.WhatsApp.WhatsAppVerification>();
        // Speech recognition can be slow on long recordings; give up after 30 seconds instead of hanging the app.
        services.AddHttpClient<ISpeechToText, OpenAiCompatibleSpeechToText>(c => c.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }

    public static IServiceCollection AddApiBehaviour(this IServiceCollection services, IConfiguration config)
    {
        services.AddControllers()
            // Enums travel as readable camelCase strings: "qurbani", "perMaund", "male".
            .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)))
            .ConfigureApiBehaviorOptions(o =>
            {
                // Validation errors use the same shape as every other error, plus a "code".
                o.InvalidModelStateResponseFactory = ctx =>
                {
                    var pd = new ValidationProblemDetails(ctx.ModelState) { Status = 400, Title = "Validation failed" };
                    pd.Extensions["code"] = ErrorCodes.Validation;
                    pd.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
                    return new BadRequestObjectResult(pd);
                };
            });

        services.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
            c.ProblemDetails.Extensions.TryAdd("traceId", c.HttpContext.TraceIdentifier));
        services.AddExceptionHandler<GlobalExceptionHandler>();

        var origins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        // Local testing only: let the web version of the app be opened from any address (localhost, PC's Wi-Fi IP, any port).
        // Safe here because login uses bearer tokens, not cookies. Never set this on a live server.
        var allowAny = config.GetValue<bool>("Cors:AllowAnyOrigin");
        services.AddCors(o => o.AddDefaultPolicy(p =>
        {
            if (allowAny) p.AllowAnyOrigin(); else p.WithOrigins(origins);
            p.AllowAnyHeader().AllowAnyMethod();
        }));

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Login/register: 10 attempts per minute per IP by default (stops password guessing).
            var permit = config.GetValue("RateLimiting:AuthPermitPerMinute", 10);
            o.AddPolicy(AuthConstants.AuthRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Speech recognition costs money per recording: 20 per 10 minutes per user is plenty for talking to the app.
            o.AddPolicy("voice", http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.FindFirst("sub")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
            o.OnRejected = async (ctx, ct) =>
            {
                var pd = new ProblemDetails { Status = 429, Title = "Too many requests", Detail = "Please wait a minute and try again." };
                pd.Extensions["code"] = ErrorCodes.RateLimited;
                await ctx.HttpContext.Response.WriteAsJsonAsync(pd, ct);
            };
        });

        services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database");
        services.AddOpenApi();
        return services;
    }
}
