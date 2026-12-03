namespace Belot.WebApi.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Belot.Engine;
using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Npgsql;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class MultiplayerV2LobbyIntegrationTests
{
    private const string BasePath = "/api/multiplayer/v2/lobbies";

    [Fact]
    public async Task DisabledAndAuthenticationAreEnforced()
    {
        using var disabled = new ApiFactory();
        using var disabledClient = disabled.CreateClient();
        var hidden = await disabledClient.PostAsync(BasePath, null);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal("no-store", hidden.Headers.CacheControl!.ToString());

        using var root = new ApiFactory();
        using var enabled = Configure(root);
        using var client = enabled.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(BasePath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(BasePath + "/anything")).StatusCode);
        using var invalid = ApiFactory.CreateAuthenticatedRequest(HttpMethod.Post, BasePath, "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(invalid)).StatusCode);
        using var expired = ApiFactory.CreateAuthenticatedRequest(
            HttpMethod.Post, BasePath, ApiFactory.CreateAccessToken("expired", expires: DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(expired)).StatusCode);
    }

    [Fact]
    public async Task EnablingRequiresKeysMaintenanceAndValidLimits()
    {
        using var root = new ApiFactory();
        using var noKeys = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Multiplayer:V2:Enabled"] = "true",
                ["Multiplayer:Maintenance:Enabled"] = "true",
            })));
        Assert.ThrowsAny<Exception>(() => noKeys.CreateClient());

        using var root2 = new ApiFactory();
        using var noMaintenance = Configure(root2, new Dictionary<string, string?> { ["Multiplayer:Maintenance:Enabled"] = "false" });
        Assert.ThrowsAny<Exception>(() => noMaintenance.CreateClient());

        using var root3 = new ApiFactory();
        using var invalidLimits = Configure(root3, new Dictionary<string, string?> { ["Multiplayer:V2:RedemptionUserPerMinute"] = "0" });
        Assert.ThrowsAny<Exception>(() => invalidLimits.CreateClient());
    }

    [Fact]
    public async Task InMemoryLobbyContractAndPrivacy()
    {
        using var root = new ApiFactory(profileDisplayNameProvider: ProfileNames());
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(root, clock: clock);
        using var client = factory.CreateClient();
        await ExerciseAsync(client, factory.Services, clock);
        await ExerciseControlsAsync(client, factory);
    }

    [MultiplayerPrestartRepositoryTests.PostgresPrestartFact]
    public async Task PostgresLobbyContractAndPrivacy()
    {
        var connectionString = Environment.GetEnvironmentVariable(MultiplayerPrestartRepositoryTests.PostgresPrestartFactAttribute.ConnectionStringEnvironmentVariable)!;
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Host is not ("localhost" or "127.0.0.1" or "::1")
            || string.IsNullOrEmpty(builder.Database)
            || !builder.Database.StartsWith("belot_test_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Tests require a disposable loopback belot_test_ database.");
        }

        var databaseName = "belot_test_v2_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        #pragma warning disable CA2100
        await using (var createDatabase = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\";", admin))
        {
            await createDatabase.ExecuteNonQueryAsync();
        }
        #pragma warning restore CA2100

        try
        {
            builder.Database = databaseName;
            await using (var dataSource = NpgsqlDataSource.Create(builder.ConnectionString))
            {
                await using var connection = await dataSource.OpenConnectionAsync();
                await using var roles = new NpgsqlCommand(
                    """
                    DO $roles$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN CREATE ROLE authenticated NOLOGIN; END IF;
                    END $roles$;
                    """,
                    connection);
                await roles.ExecuteNonQueryAsync();
                foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Migrations"), "*.sql").OrderBy(path => path, StringComparer.Ordinal))
                {
                    var sql = await File.ReadAllTextAsync(file);
                    #pragma warning disable CA2100
                    await using var migration = new NpgsqlCommand(sql, connection);
                    #pragma warning restore CA2100
                    await migration.ExecuteNonQueryAsync();
                }
            }

            using var root = new ApiFactory(multiplayerConnectionString: builder.ConnectionString, profileDisplayNameProvider: ProfileNames());
            var clock = new CoordinatedMultiplayerStartTests.Clock();
            using var factory = Configure(root, clock: clock);
            using var client = factory.CreateClient();
            await ExerciseAsync(client, factory.Services, clock);
            await ExerciseControlsAsync(client, factory);
        }
        finally
        {
            #pragma warning disable CA2100
            await using var dropDatabase = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\" WITH (FORCE);", admin);
            #pragma warning restore CA2100
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task SharedBudgetsCoverMalformedBodiesAndCreationAndIp()
    {
        using var root = new ApiFactory();
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(
            root,
            new Dictionary<string, string?>
            {
                ["Multiplayer:V2:RedemptionUserPerMinute"] = "2",
                ["Multiplayer:V2:RedemptionIpPerMinute"] = "3",
                ["Multiplayer:V2:CreationUserPerMinute"] = "1",
            },
            clock);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"linkToken\":\"bad\"}", "10.0.0.1")).StatusCode);
        var limited = await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{", "10.0.0.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "b", HttpMethod.Post, BasePath + "/redeem", "{", "10.0.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, "c", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "c", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.2")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, "a", HttpMethod.Post, BasePath, null, "10.0.0.3")).StatusCode);
        var createLimit = await SendAsync(client, "a", HttpMethod.Post, BasePath, null, "10.0.0.3");
        Assert.Equal(HttpStatusCode.TooManyRequests, createLimit.StatusCode);
        Assert.NotNull(createLimit.Headers.RetryAfter);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.1")).StatusCode);
    }

    [Fact]
    public async Task HourlyBudgetsAndPartitionCapacityFailClosed()
    {
        using var root = new ApiFactory();
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(
            root,
            new Dictionary<string, string?>
            {
                ["Multiplayer:V2:RedemptionUserPerMinute"] = "2",
                ["Multiplayer:V2:RedemptionUserPerHour"] = "2",
                ["Multiplayer:V2:RedemptionIpPerHour"] = "2",
                ["Multiplayer:V2:MaximumPartitions"] = "4",
            },
            clock);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.1")).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"linkToken\":\"bad\"}", "10.0.0.1")).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        var userLimited = await SendAsync(client, "a", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.2");
        Assert.Equal(HttpStatusCode.TooManyRequests, userLimited.StatusCode);
        Assert.True(userLimited.Headers.RetryAfter!.Delta > TimeSpan.FromMinutes(50));
        var ipLimited = await SendAsync(client, "b", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, ipLimited.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, "c", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.3")).StatusCode);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "c", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}", "10.0.0.3")).StatusCode);
    }

    [Fact]
    public async Task ConcurrentRedemptionsCannotExceedBudget()
    {
        var limiter = new MultiplayerV2RateLimiter(
            Options.Create(new MultiplayerV2Options()),
            new CoordinatedMultiplayerStartTests.Clock());
        var attempts = await Task.WhenAll(Enumerable.Range(0, 100).Select(index => Task.Run(() =>
            limiter.TryAcquire(MultiplayerV2RateKind.Redeem, "user", "127.0.0.1", out _))));
        Assert.Equal(5, attempts.Count(accepted => accepted));
    }

    [Fact]
    public async Task MutationBudgetIncludesRotationAndMalformedBodies()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root, new Dictionary<string, string?> { ["Multiplayer:V2:MutationUserPerMinute"] = "2" });
        using var client = factory.CreateClient();
        var creation = await SendAsync(client, "limited", HttpMethod.Post, BasePath);
        var id = JsonDocument.Parse(await creation.Content.ReadAsStringAsync()).RootElement.GetProperty("lobby").GetProperty("roomId").GetString();
        var path = BasePath + "/" + id;
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "limited", HttpMethod.Post, path + "/seat", "{")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "limited", HttpMethod.Post, path + "/rotate")).StatusCode);
        var limited = await SendAsync(client, "limited", HttpMethod.Post, path + "/rotate");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
    }

    [Fact]
    public async Task StaticOpenApiDocumentsV2Controls()
    {
        using var root = new ApiFactory();
        using var client = root.CreateClient();
        var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json")).RootElement;
        var paths = document.GetProperty("paths");
        foreach (var action in new[] { "seat", "ready", "bot", "leave", "cancel", "rotate", "start" })
        {
            var post = paths.GetProperty(BasePath + "/{roomId}/" + action).GetProperty("post");
            Assert.True(post.TryGetProperty("security", out _));
            Assert.True(post.GetProperty("responses").TryGetProperty("429", out _));
        }

        Assert.True(document.GetProperty("components").GetProperty("schemas").GetProperty("MultiplayerV2LobbyResponse")
            .GetProperty("properties").TryGetProperty("isGameAvailable", out _));
    }

    [Fact]
    public async Task CommittedStartReportsPendingAutomationAndCanBeRetried()
    {
        using var root = new ApiFactory();
        using var configured = Configure(root);
        using var factory = configured.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IMultiplayerGameService>(provider => new MultiplayerGameService(
                provider.GetRequiredService<IMultiplayerRoomRepository>(),
                provider.GetRequiredService<IMultiplayerPrestartRepository>(),
                provider.GetRequiredService<MultiplayerGameStore>(),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MultiplayerGameService>>(),
                provider.GetRequiredService<IMultiplayerRealtimePublisher>(),
                provider.GetRequiredService<Func<ICoordinatedMultiplayerStart>>(),
                provider.GetRequiredService<Func<ICoordinatedMultiplayerCompletion>>(),
                room =>
                {
                    var match = new BelotMatch(options: new BelotMatchOptions
                    {
                        FirstToPlay = PlayerPosition.South,
                        HumanSeats = PlayerPosition.East | PlayerPosition.North,
                        RecordHistory = true,
                    });
                    match.Start();
                    return new ActiveMultiplayerGame(room.RoomId, room, match, room.BotProfiles, new IPlayer?[] { new FailingPlayer(), null, null, null });
                })))));
        using var client = factory.CreateClient();
        var creation = await SendAsync(client, "host-fail", HttpMethod.Post, BasePath);
        var created = JsonDocument.Parse(await creation.Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("lobby").GetProperty("roomId").GetString()!;
        var pin = created.GetProperty("pin").GetString();
        var path = BasePath + "/" + id;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest-fail", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host-fail", HttpMethod.Post, path + "/seat", "{\"seat\":\"East\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest-fail", HttpMethod.Post, path + "/seat", "{\"seat\":\"North\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host-fail", HttpMethod.Post, path + "/bot", "{\"seat\":\"South\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host-fail", HttpMethod.Post, path + "/bot", "{\"seat\":\"West\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host-fail", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest-fail", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var start = await SendAsync(client, "host-fail", HttpMethod.Post, path + "/start");
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var result = JsonDocument.Parse(await start.Content.ReadAsStringAsync()).RootElement;
            Assert.True(result.GetProperty("automationPending").GetBoolean());
            Assert.Equal("Started", result.GetProperty("lobby").GetProperty("status").GetString());
            Assert.True(result.GetProperty("lobby").GetProperty("isGameAvailable").GetBoolean());
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest-fail", HttpMethod.Get, "/api/multiplayer/games/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(client, "guest-fail", HttpMethod.Post, "/api/multiplayer/games/" + id + "/automation/resume")).StatusCode);
    }

    private static WebApplicationFactory<Program> Configure(
        ApiFactory root, Dictionary<string, string?>? overrides = null, TimeProvider? clock = null) =>
        root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Multiplayer:V2:Enabled"] = "true",
                    ["Multiplayer:Maintenance:Enabled"] = "true",
                    ["Multiplayer:Maintenance:Interval"] = "01:00:00",
                    ["LobbyInvitations:CurrentKeyId"] = "test",
                    ["LobbyInvitations:Keys:test"] = Convert.ToBase64String(new byte[32]),
                };
                if (overrides is not null)
                {
                    foreach (var entry in overrides)
                    {
                        settings[entry.Key] = entry.Value;
                    }
                }

                configuration.AddInMemoryCollection(settings);
            });
            if (clock is not null)
            {
                builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton(clock)));
            }
        });

    private static async Task ExerciseAsync(HttpClient client, IServiceProvider services, CoordinatedMultiplayerStartTests.Clock clock)
    {
        var create = await SendAsync(client, "host", HttpMethod.Post, BasePath);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal("no-store", create.Headers.CacheControl!.ToString());
        var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement;
        var lobby = created.GetProperty("lobby");
        var id = lobby.GetProperty("roomId").GetString()!;
        var pin = created.GetProperty("pin").GetString()!;
        var token = created.GetProperty("linkToken").GetString()!;
        Assert.Equal(6, pin.Length);
        Assert.Equal(43, token.Length);
        Assert.Equal(BasePath + "/" + id, create.Headers.Location!.ToString());
        Assert.True(lobby.GetProperty("isHost").GetBoolean());
        Assert.Equal(4, lobby.GetProperty("maximumHumanPlayers").GetInt32());
        Assert.Equal(clock.GetUtcNow().AddHours(24), lobby.GetProperty("expiresAt").GetDateTimeOffset());

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "outsider", HttpMethod.Get, BasePath + "/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "host", HttpMethod.Get, "/api/multiplayer/lobbies/" + id)).StatusCode);
        var rooms = services.GetRequiredService<IMultiplayerPrestartRepository>();
        await rooms.SelectSeatAsync(id, "host", PlayerPosition.West, CancellationToken.None);
        await rooms.SetBotAsync(id, "host", PlayerPosition.North, "skilled", CancellationToken.None);
        var join = await SendAsync(client, "guest", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }));
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        var text = await join.Content.ReadAsStringAsync();
        Assert.DoesNotContain(pin, text, StringComparison.Ordinal);
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"userId\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hostUserId", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("attempt", text, StringComparison.OrdinalIgnoreCase);
        var joined = JsonDocument.Parse(text).RootElement;
        Assert.False(joined.GetProperty("isHost").GetBoolean());
        Assert.Equal("West", joined.GetProperty("players")[0].GetProperty("seat").GetString());
        Assert.Equal("Host display", joined.GetProperty("players")[0].GetProperty("displayName").GetString());
        Assert.Equal("Guest display", joined.GetProperty("players")[1].GetProperty("displayName").GetString());
        Assert.True(joined.GetProperty("players")[0].GetProperty("isHost").GetBoolean());
        Assert.Equal(JsonValueKind.Null, joined.GetProperty("players")[1].GetProperty("seat").ValueKind);
        Assert.Single(joined.GetProperty("bots").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { linkToken = token }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest", HttpMethod.Get, BasePath + "/" + id)).StatusCode);
        await rooms.SetBotAsync(id, "host", PlayerPosition.North, null, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { linkToken = token }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest3", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "guest4", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "other", HttpMethod.Post, BasePath + "/redeem", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "other", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin, linkToken = token }))).StatusCode);
        var invalid = await SendAsync(client, "other", HttpMethod.Post, BasePath + "/redeem", "{\"pin\":\"bad\"}");
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        var registry = services.GetRequiredService<ILobbyInvitationRegistry>();
        var wrongMode = await registry.IssueAsync(new LobbyInvitationRequest(
            LobbyInvitationMode.TeamMatch,
            "v2-wrong-mode-" + id));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, wrongMode.Status);
        var wrong = await SendAsync(client, "other", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin = wrongMode.Code }));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        Assert.Equal(await invalid.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync());
        var wrongLink = await SendAsync(client, "other-link", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { linkToken = wrongMode.LinkToken }));
        Assert.Equal(HttpStatusCode.NotFound, wrongLink.StatusCode);
        Assert.Equal(await invalid.Content.ReadAsStringAsync(), await wrongLink.Content.ReadAsStringAsync());
        clock.Advance(TimeSpan.FromHours(24));
        var expired = await SendAsync(client, "other", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }));
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
        Assert.Equal(await invalid.Content.ReadAsStringAsync(), await expired.Content.ReadAsStringAsync());
        var expiredLink = await SendAsync(client, "other-link", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { linkToken = token }));
        Assert.Equal(HttpStatusCode.NotFound, expiredLink.StatusCode);
        Assert.Equal(await invalid.Content.ReadAsStringAsync(), await expiredLink.Content.ReadAsStringAsync());
    }

    private static async Task ExerciseControlsAsync(HttpClient client, WebApplicationFactory<Program> factory)
    {
        var creation = await SendAsync(client, "host2", HttpMethod.Post, BasePath);
        var created = JsonDocument.Parse(await creation.Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("lobby").GetProperty("roomId").GetString()!;
        var pin = created.GetProperty("pin").GetString()!;
        var token = created.GetProperty("linkToken").GetString()!;
        var path = BasePath + "/" + id;
        Assert.False(created.GetProperty("lobby").GetProperty("isGameAvailable").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "outsider", HttpMethod.Post, path + "/start")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "host2", HttpMethod.Post, path + "/start")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "host2", HttpMethod.Post, path + "/leave")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "host2", HttpMethod.Post, path + "/seat", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":\"invalid\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "guest2", HttpMethod.Get, "/api/multiplayer/games/" + id)).StatusCode);
        await using (var waitingHub = CreateHub(factory, "guest2"))
        {
            await waitingHub.StartAsync();
            await Assert.ThrowsAsync<HubException>(() => waitingHub.InvokeAsync<MultiplayerRealtimeSubscriptionResult>("JoinRoom", id, 0L, -1));
            await Assert.ThrowsAsync<HubException>(() => waitingHub.InvokeAsync<MultiplayerRealtimeSubscriptionResult>("JoinGame", id, 0L, -1));
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/rotate")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/start")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/seat", "{\"seat\":\"South\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/seat", "{\"seat\":\"North\",\"userId\":\"host2\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/seat", "{\"seat\":null}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/ready", "{\"isReady\":false}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/seat", "{\"seat\":null}")).StatusCode);

        var rotated = await SendAsync(client, "host2", HttpMethod.Post, path + "/rotate");
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var credentials = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync()).RootElement;
        var newPin = credentials.GetProperty("pin").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "late2", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "late2", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { linkToken = token }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "departed", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin = newPin }))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, "departed", HttpMethod.Post, path + "/leave")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "departed", HttpMethod.Get, path)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/seat", "{\"seat\":\"North\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":\"beginner\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":null}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"East\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/bot", "{\"seat\":\"West\",\"profileId\":\"random\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "host2", HttpMethod.Post, path + "/start")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "guest2", HttpMethod.Post, path + "/ready", "{\"isReady\":true}")).StatusCode);
        var starts = await Task.WhenAll(
            SendAsync(client, "host2", HttpMethod.Post, path + "/start"),
            SendAsync(client, "host2", HttpMethod.Post, path + "/start"));
        foreach (var start in starts)
        {
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var result = JsonDocument.Parse(await start.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("Started", result.GetProperty("lobby").GetProperty("status").GetString());
            Assert.True(result.GetProperty("lobby").GetProperty("isGameAvailable").GetBoolean());
        }

        var gamePath = "/api/multiplayer/games/" + id;
        foreach (var (user, seat) in new[] { ("host2", "South"), ("guest2", "North") })
        {
            var response = await SendAsync(client, user, HttpMethod.Get, gamePath);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(seat, json.GetProperty("yourSeat").GetString());
            Assert.True(json.GetProperty("state").TryGetProperty("hand", out _));
            await using var hub = CreateHub(factory, user);
            await hub.StartAsync();
            await hub.InvokeAsync<MultiplayerRealtimeSubscriptionResult>("JoinGame", id, 0L, -1);
        }

        foreach (var user in new[] { "departed", "outsider" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, user, HttpMethod.Get, gamePath)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, user, HttpMethod.Post, gamePath + "/actions", "{\"expectedRevision\":0,\"idempotencyKey\":\"x\",\"bid\":\"Pass\"}")).StatusCode);
            await using var hub = CreateHub(factory, user);
            await hub.StartAsync();
            await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<MultiplayerRealtimeSubscriptionResult>("JoinGame", id, 0L, -1));
        }

        var events = Channel.CreateUnbounded<JsonElement>();
        await using var gameplayHub = CreateHub(factory, "guest2");
        gameplayHub.On<JsonElement>("GameEvent", gameEvent => events.Writer.TryWrite(gameEvent));
        await gameplayHub.StartAsync();
        await gameplayHub.InvokeAsync<MultiplayerRealtimeSubscriptionResult>("JoinGame", id, 0L, -1);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, gamePath + "/actions", "{\"expectedRevision\":0,\"idempotencyKey\":\"move-1\",\"bid\":\"Pass\"}")).StatusCode);
        var publicEvent = await events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(id, publicEvent.GetProperty("gameId").GetString());
        Assert.DoesNotContain("\"hand\"", publicEvent.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "host2", HttpMethod.Post, gamePath + "/actions", "{\"expectedRevision\":0,\"idempotencyKey\":\"move-1\",\"bid\":\"Pass\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "host2", HttpMethod.Post, path + "/cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "host2", HttpMethod.Post, path + "/rotate")).StatusCode);
        var cancelCreation = await SendAsync(client, "cancel-host", HttpMethod.Post, BasePath);
        var cancelCreated = JsonDocument.Parse(await cancelCreation.Content.ReadAsStringAsync()).RootElement;
        var cancelId = cancelCreated.GetProperty("lobby").GetProperty("roomId").GetString()!;
        var cancelPin = cancelCreated.GetProperty("pin").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "cancel-host", HttpMethod.Post, BasePath + "/" + cancelId + "/cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "late-cancel", HttpMethod.Post, BasePath + "/redeem", JsonSerializer.Serialize(new { pin = cancelPin }))).StatusCode);
    }

    private static HubConnection CreateHub(WebApplicationFactory<Program> factory, string user)
    {
        var token = ApiFactory.CreateAccessToken(user);
        return new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/multiplayer", options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var webSocket = factory.Server.CreateWebSocketClient();
                    webSocket.ConfigureRequest = request => request.Headers["Authorization"] = $"Bearer {token}";
                    return await webSocket.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string user, HttpMethod method, string path, string? json = null, string? ip = null)
    {
        using var request = ApiFactory.CreateAuthenticatedRequest(method, path, ApiFactory.CreateAccessToken(user));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (ip is not null)
        {
            request.Headers.Add("X-Test-Client-Ip", ip);
        }

        return await client.SendAsync(request);
    }

    private static TestProfileDisplayNameProvider ProfileNames()
    {
        var names = new TestProfileDisplayNameProvider();
        names.SetDisplayName("host", "Host display");
        names.SetDisplayName("guest", "Guest display");
        return names;
    }

    private sealed class FailingPlayer : IPlayer
    {
        public BidType GetBid(PlayerGetBidContext context) => throw new InvalidOperationException("Simulated bot failure.");

        public IList<Announce> GetAnnounces(PlayerGetAnnouncesContext context) => throw new InvalidOperationException("Simulated bot failure.");

        public PlayCardAction PlayCard(PlayerPlayCardContext context) => throw new InvalidOperationException("Simulated bot failure.");

        public void EndOfTrick(IEnumerable<PlayCardAction> trickActions)
        {
        }

        public void EndOfRound(RoundResult roundResult)
        {
        }

        public void EndOfGame(GameResult gameResult)
        {
        }
    }
}
