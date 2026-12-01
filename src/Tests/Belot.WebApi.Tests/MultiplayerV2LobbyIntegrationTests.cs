namespace Belot.WebApi.Tests;

using System.Net;
using System.Text;
using System.Text.Json;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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
        foreach (var action in new[] { "seat", "ready", "bot", "leave", "cancel", "rotate", "start" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "host", HttpMethod.Post, BasePath + "/" + id + "/" + action, "{}")).StatusCode);
        }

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
        var wrongMode = await registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.TeamMatch, "v2-wrong-mode"));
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
}
