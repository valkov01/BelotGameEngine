using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.IdentityModel.Tokens;

using Belot.WebApi;

var builder = WebApplication.CreateBuilder(args);
var rateLimit = Math.Clamp(builder.Configuration.GetValue("RateLimit:PermitLimit", 120), 1, 10000);
var rateWindowSeconds = Math.Clamp(builder.Configuration.GetValue("RateLimit:WindowSeconds", 60), 1, 3600);
var supabaseAuthority = builder.Configuration["Authentication:Supabase:Authority"];
var supabaseIssuer = builder.Configuration["Authentication:Supabase:Issuer"] ?? supabaseAuthority;
var supabaseAudience = builder.Configuration["Authentication:Supabase:Audience"] ?? "authenticated";
var supabaseJwtSecret = builder.Configuration["Authentication:Supabase:JwtSecret"];
var postgresConnectionString = builder.Configuration.GetConnectionString("Multiplayer")
    ?? builder.Configuration["Multiplayer:PostgresConnectionString"];
var validSupabaseAlgorithms = string.IsNullOrEmpty(supabaseJwtSecret)
    ? new[] { SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.RsaSha256 }
    : new[] { SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.RsaSha256, SecurityAlgorithms.HmacSha256 };

if (!string.IsNullOrEmpty(supabaseJwtSecret) && Encoding.UTF8.GetByteCount(supabaseJwtSecret) < 32)
{
    throw new InvalidOperationException("Authentication:Supabase:JwtSecret must contain at least 32 UTF-8 bytes.");
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = string.IsNullOrWhiteSpace(supabaseAuthority) ? null : supabaseAuthority;
        options.Audience = supabaseAudience;
        options.MapInboundClaims = false;
        options.RequireHttpsMetadata = true;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = supabaseIssuer,
            ValidateAudience = true,
            ValidAudience = supabaseAudience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = validSupabaseAlgorithms,
            ClockSkew = TimeSpan.FromSeconds(30),
        };
        if (!string.IsNullOrEmpty(supabaseJwtSecret))
        {
            options.TokenValidationParameters.IssuerSigningKey =
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(supabaseJwtSecret));
        }

        options.Events.OnMessageReceived = context =>
        {
            if (context.Request.Path.StartsWithSegments("/hubs/multiplayer")
                && context.Request.Query.TryGetValue("access_token", out var accessToken))
            {
                context.Token = accessToken;
            }

            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Multiplayer", policy => policy
        .RequireAuthenticatedUser()
        .RequireClaim("sub"));
});

builder.Services.AddCors(options =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
    if (origins.Any(origin => string.Equals(origin.Trim(), "*", StringComparison.Ordinal)))
    {
        throw new InvalidOperationException("Cors:AllowedOrigins must not contain wildcard origins.");
    }

    options.AddDefaultPolicy(policy =>
    {
        if (origins.Length > 0)
        {
            policy
                .WithOrigins(origins)
                .WithMethods("GET", "POST", "DELETE", "OPTIONS")
                .AllowAnyHeader()
                .WithExposedHeaders(
                    RateLimitDiagnostics.SourceHeader,
                    RateLimitDiagnostics.PolicyHeader,
                    "Retry-After")
                .AllowCredentials();
        }
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, _) =>
    {
        var retryAfter = context.Lease.TryGetMetadata(
            System.Threading.RateLimiting.MetadataName.RetryAfter,
            out var value)
                ? value
                : TimeSpan.FromSeconds(rateWindowSeconds);
        return new ValueTask(RateLimitDiagnostics.RejectAsync(
            context.HttpContext,
            "legacy-ip",
            RateLimitDiagnostics.HashPartition(
                context.HttpContext.Connection.RemoteIpAddress?.ToString()),
            retryAfter));
    };
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimit,
                Window = TimeSpan.FromSeconds(rateWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
});
builder.Services.AddSingleton<HybridRateLimiter>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GameStore>();
builder.Services.AddSingleton<GameService>();
builder.Services.AddSingleton<DebugHandsAccess>();
builder.Services
    .AddHttpClient(
        "MultiplayerProfileLookup",
        client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IProfileDisplayNameProvider>(services =>
    new LovableProfileDisplayNameProvider(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("MultiplayerProfileLookup"),
        services.GetRequiredService<IConfiguration>(),
        services.GetRequiredService<ILogger<LovableProfileDisplayNameProvider>>()));
builder.Services.AddSingleton<MultiplayerGameStore>();
builder.Services.AddSingleton<IMultiplayerGameRevisionProvider>(
    services => services.GetRequiredService<MultiplayerGameStore>());
builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddSingleton<MultiplayerRealtimePublisher>();
builder.Services.AddSingleton<IMultiplayerRealtimePublisher>(
    services => services.GetRequiredService<MultiplayerRealtimePublisher>());
if (string.IsNullOrWhiteSpace(postgresConnectionString))
{
    builder.Services.AddSingleton<InMemoryMultiplayerRoomRepository>();
    builder.Services.AddSingleton<IMultiplayerRoomRepository>(services => services.GetRequiredService<InMemoryMultiplayerRoomRepository>());
    builder.Services.AddSingleton<IMultiplayerPrestartRepository>(services => services.GetRequiredService<InMemoryMultiplayerRoomRepository>());
}
else
{
    builder.Services.AddSingleton<PostgresMultiplayerRoomRepository>();
    builder.Services.AddSingleton<IMultiplayerRoomRepository>(services => services.GetRequiredService<PostgresMultiplayerRoomRepository>());
    builder.Services.AddSingleton<IMultiplayerPrestartRepository>(services => services.GetRequiredService<PostgresMultiplayerRoomRepository>());
}

builder.Services.AddLobbyInvitationRegistry(builder.Configuration);
builder.Services.AddOptions<MultiplayerV2Options>()
    .Bind(builder.Configuration.GetSection(MultiplayerV2Options.SectionName))
    .Validate(options => options.ValidLimits(), "Multiplayer v2 rate limit bounds are invalid.")
    .Validate(options => !options.Enabled || builder.Configuration.GetValue("Multiplayer:Maintenance:Enabled", false),
        "Multiplayer v2 requires multiplayer maintenance.")
    .Validate(options => !options.Enabled || V2InvitationConfigurationValid(builder.Configuration),
        "Multiplayer v2 requires valid lobby invitation keys.")
    .ValidateOnStart();
builder.Services.AddSingleton<MultiplayerV2RateLimiter>();
builder.Services.AddSingleton<MultiplayerV2LobbyService>();
builder.Services.AddOptions<TeamMatchV2Options>()
    .Bind(builder.Configuration.GetSection(TeamMatchV2Options.SectionName))
    .Validate(
        options => options.ValidLimits(),
        "Team Match v2 rate limit bounds are invalid.")
    .Validate(options => !options.Enabled
        || builder.Configuration.GetValue(
            "TeamMatch:Maintenance:Enabled",
            false),
        "Team Match v2 requires Team Match maintenance.")
    .Validate(options => !options.Enabled
        || V2InvitationConfigurationValid(builder.Configuration),
        "Team Match v2 requires valid lobby invitation keys.")
    .ValidateOnStart();
builder.Services.AddSingleton<TeamMatchV2RateLimiter>();
builder.Services.AddSingleton<Func<ICoordinatedMultiplayerStart>>(services => () =>
{
    var invitations = services.GetRequiredService<ILobbyInvitationRegistry>();
    return invitations switch
    {
        InMemoryLobbyInvitationRegistry memory => new InMemoryCoordinatedMultiplayerStart(
            memory, services.GetRequiredService<InMemoryMultiplayerRoomRepository>()),
        PostgresLobbyInvitationRegistry postgres => postgres,
        _ => throw new InvalidOperationException("The invitation provider does not support coordinated multiplayer start."),
    };
});
builder.Services.AddSingleton<Func<ICoordinatedMultiplayerClosure>>(services => () =>
{
    var invitations = services.GetRequiredService<ILobbyInvitationRegistry>();
    return invitations switch
    {
        InMemoryLobbyInvitationRegistry memory => new InMemoryCoordinatedMultiplayerClosure(
            memory, services.GetRequiredService<InMemoryMultiplayerRoomRepository>()),
        PostgresLobbyInvitationRegistry postgres => postgres,
        _ => throw new InvalidOperationException("The invitation provider does not support coordinated multiplayer closure."),
    };
});
builder.Services.AddSingleton<Func<ICoordinatedMultiplayerCompletion>>(services => () =>
{
    var invitations = services.GetRequiredService<ILobbyInvitationRegistry>();
    return invitations switch
    {
        InMemoryLobbyInvitationRegistry memory => new InMemoryCoordinatedMultiplayerCompletion(
            memory, services.GetRequiredService<InMemoryMultiplayerRoomRepository>()),
        PostgresLobbyInvitationRegistry postgres => postgres,
        _ => throw new InvalidOperationException("The invitation provider does not support coordinated multiplayer completion."),
    };
});
builder.Services.AddOptions<MultiplayerMaintenanceOptions>()
    .Bind(builder.Configuration.GetSection(MultiplayerMaintenanceOptions.SectionName))
    .Validate(
        options => options.Interval >= TimeSpan.FromSeconds(1)
            && options.Interval <= TimeSpan.FromDays(1)
            && options.BatchSize is >= 1 and <= PrestartClosurePolicy.MaximumBatchSize,
        "Multiplayer maintenance bounds are invalid.")
    .ValidateOnStart();
builder.Services.AddHostedService<MultiplayerMaintenanceService>();
builder.Services.AddSingleton<MultiplayerRoomService>();
builder.Services.AddSingleton<IRoomMembershipService>(services => services.GetRequiredService<MultiplayerRoomService>());
builder.Services.AddSingleton<ISeatAssignmentService>(services => services.GetRequiredService<MultiplayerRoomService>());
builder.Services.AddSingleton<IMultiplayerGameService, MultiplayerGameService>();
builder.Services
    .AddOptions<TeamMatchAutomationOptions>()
    .Bind(builder.Configuration.GetSection(TeamMatchAutomationOptions.SectionName))
    .Validate(
        options => options.MaximumActiveMatches is >= 1 and <= 1000
            && options.WakeupQueueCapacity is >= 1 and <= 4096
            && options.ActionsPerCycle is >= 1 and <= 128
            && options.IdleScanMilliseconds is >= 10 and <= 60000
            && options.InterActionDelayMilliseconds is >= 0 and <= 1000
            && options.MaximumDecisionRetries is >= 0 and <= 20
            && options.RetryDelayMilliseconds is >= 10 and <= 60000,
        "TeamMatch automation bounds are invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<TeamMatchLobbyService>();
builder.Services.AddSingleton<TeamMatchCoordinatedCreationService>();
builder.Services.AddSingleton<TeamMatchCoordinatedAdmissionService>();
builder.Services.AddSingleton<TeamMatchCoordinatedRotationService>();
builder.Services.AddSingleton(services =>
    new TeamMatchCoordinatedNamedInvitationService(
        services.GetRequiredService<TeamMatchLobbyService>(),
        services));
builder.Services.AddSingleton<TeamMatchCoordinatedStartService>();
builder.Services.AddSingleton<TeamMatchCoordinatedLifecycleService>();
builder.Services.AddSingleton<Func<TeamMatchCoordinatedLifecycleService>>(
    services => () =>
        services.GetRequiredService<TeamMatchCoordinatedLifecycleService>());
builder.Services.AddSingleton<Func<ILobbyInvitationRegistry>>(
    services => () =>
        services.GetRequiredService<ILobbyInvitationRegistry>());
builder.Services.AddOptions<TeamMatchMaintenanceOptions>()
    .Bind(builder.Configuration.GetSection(
        TeamMatchMaintenanceOptions.SectionName))
    .Validate(
        options =>
            options.Interval >= TimeSpan.FromSeconds(1)
            && options.Interval <= TimeSpan.FromDays(1)
            && options.BatchSize is >= 1 and <= 64,
        "Team Match maintenance bounds are invalid.")
    .ValidateOnStart();
builder.Services.AddHostedService<TeamMatchMaintenanceService>();
builder.Services.AddHostedService<TeamMatchBotAutomationService>();

var app = builder.Build();

if (string.IsNullOrWhiteSpace(postgresConnectionString))
{
    app.Logger.LogWarning("Multiplayer lobbies are using process-local storage. Configure Multiplayer:PostgresConnectionString for durable lobby persistence.");
}

app.UseRouting();
bool HybridRateLimitEnabled() =>
    app.Configuration.GetValue("RateLimit:Hybrid:Enabled", false);
bool IsTeamMatchEndpoint(HttpContext context) =>
    context.GetEndpoint()?.Metadata.GetMetadata<TeamMatchRateLimitMetadata>() is not null;
bool IsTeamMatchV2Endpoint(HttpContext context) =>
    context.Request.Path.StartsWithSegments("/api/team-matches/v2");
app.UseCors();
app.Use(async (context, next) =>
{
    var multiplayerV2 = context.Request.Path.StartsWithSegments(
        "/api/multiplayer/v2/lobbies");
    var teamMatchV2 = context.Request.Path.StartsWithSegments(
        "/api/team-matches/v2");
    if (multiplayerV2 || teamMatchV2)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        var enabled = multiplayerV2
            ? context.RequestServices.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<MultiplayerV2Options>>()
                .Value.Enabled
            : context.RequestServices.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<TeamMatchV2Options>>()
                .Value.Enabled;
        if (!enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
    }

    await next();
});
app.UseWhen(
    IsTeamMatchV2Endpoint,
    branch => branch.UseMiddleware<TeamMatchV2IngressRateLimitMiddleware>());
app.UseWhen(
    context => HybridRateLimitEnabled() && IsTeamMatchEndpoint(context),
    branch => branch.UseMiddleware<HybridIpRateLimitMiddleware>());
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var rate = context.GetEndpoint()?.Metadata.GetMetadata<MultiplayerV2RateMetadata>();
    if (rate is not null)
    {
        var userId = context.User.FindFirst("sub")?.Value;
        if (context.User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var limiter = context.RequestServices.GetRequiredService<MultiplayerV2RateLimiter>();
        if (!limiter.TryAcquire(rate.Kind, userId, context.Connection.RemoteIpAddress?.ToString(), out var retryAfter))
        {
            await RateLimitDiagnostics.RejectAsync(context, "multiplayer-v2", "redacted", retryAfter);
            return;
        }
    }

    await next();
});
app.UseWhen(
    _ => HybridRateLimitEnabled(),
    branch => branch.UseMiddleware<TeamMatchRateLimitMiddleware>());
app.UseWhen(
    IsTeamMatchV2Endpoint,
    branch => branch.UseMiddleware<
        TeamMatchV2AuthenticatedRateLimitMiddleware>());
app.UseWhen(
    context => !IsTeamMatchV2Endpoint(context)
        && (!HybridRateLimitEnabled() || !IsTeamMatchEndpoint(context)),
    branch => branch.UseRateLimiter());
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new HealthResponse("ok")));
app.MapGet("/api/bots", () => Results.Ok(BotProfiles.All));
app.MapMultiplayerRoomEndpoints();
app.MapMultiplayerV2LobbyEndpoints();
app.MapTeamMatchV2LobbyEndpoints();
app.MapTeamMatchLobbyEndpoints();
app.MapTeamMatchHostEndpoints();
app.MapHub<MultiplayerRealtimeHub>("/hubs/multiplayer", options =>
{
    options.Transports = HttpTransportType.WebSockets | HttpTransportType.LongPolling;
});

app.MapPost("/api/games", (CreateGameRequest request, GameService games) =>
{
    var result = games.Create(request);
    return result.Error is not null
        ? Results.BadRequest(new ApiError(result.Error))
        : result.Unavailable
            ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            : Results.Created($"/api/games/{result.Game!.GameId}", result.Game);
});

app.MapGet("/api/games/{gameId}", async (string gameId, GameService games, CancellationToken cancellationToken) =>
{
    var result = await games.GetAsync(gameId, cancellationToken);
    return result is null ? Results.NotFound(new ApiError("Game not found.")) : Results.Ok(result);
});

app.MapGet("/api/games/{gameId}/debug/hands", async (
    string gameId,
    HttpContext context,
    GameService games,
    DebugHandsAccess debugAccess,
    CancellationToken cancellationToken) =>
{
    if (!debugAccess.IsEnabled)
    {
        return Results.NotFound(new ApiError("Not found."));
    }

    if (!debugAccess.IsAuthorized(context.Request.Headers["X-Belot-Debug-Key"].ToString()))
    {
        return Results.Unauthorized();
    }

    var result = await games.GetDebugHandsAsync(gameId, cancellationToken);
    return result is null ? Results.NotFound(new ApiError("Game not found.")) : Results.Ok(result);
});

app.MapPost("/api/games/{gameId}/actions", async (string gameId, GameActionRequest request, GameService games, CancellationToken cancellationToken) =>
{
    var result = await games.ActAsync(gameId, request, cancellationToken);
    return result.Status switch
    {
        GameActionStatus.NotFound => Results.NotFound(new ApiError("Game not found.")),
        GameActionStatus.Invalid => Results.BadRequest(new ApiError(result.Error!)),
        GameActionStatus.Conflict => Results.Conflict(new ApiError(result.Error!)),
        _ => Results.Ok(result.Response),
    };
});

app.Run();

static bool V2InvitationConfigurationValid(IConfiguration configuration)
{
    var options = configuration.GetSection(LobbyInvitationOptions.SectionName).Get<LobbyInvitationOptions>() ?? new LobbyInvitationOptions();
    try
    {
        _ = LobbyInvitationSettings.Create(options);
        return true;
    }
    catch (LobbyInvitationConfigurationException)
    {
        return false;
    }
}

public partial class Program
{
}

internal sealed class DebugHandsAccess
{
    private readonly bool enabled;

    private readonly byte[]? accessKeyHash;

    public DebugHandsAccess(IConfiguration configuration)
    {
        this.enabled = configuration.GetValue("Debug:RevealHandsEnabled", false);
        var accessKey = configuration["Debug:AccessKey"];
        this.accessKeyHash = string.IsNullOrEmpty(accessKey)
            ? null
            : SHA256.HashData(Encoding.UTF8.GetBytes(accessKey));
    }

    public bool IsEnabled => this.enabled && this.accessKeyHash is not null;

    public bool IsAuthorized(string? providedKey)
    {
        if (!this.IsEnabled || string.IsNullOrEmpty(providedKey))
        {
            return false;
        }

        var configuredHash = this.accessKeyHash;
        if (configuredHash is null)
        {
            return false;
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedKey));
        return CryptographicOperations.FixedTimeEquals(configuredHash, providedHash);
    }
}
