namespace Belot.WebApi.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

using Belot.Engine.Players;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Xunit;

public sealed class TeamMatchV2RateLimitIntegrationTests
{
    private const string BasePath = "/api/team-matches/v2";

    private const string InvitationKey =
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public async Task RealisticPollingAndActionsSupportPlayersSharingOneIp(
        int humanCount)
    {
        var ip = "198.51.100." + (180 + humanCount);
        using var root = new ApiFactory(teamMatchDeckSeed: 10_620);
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var match = await StartAsync(client, humanCount, ip);

        foreach (var user in match.Players)
        {
            for (var poll = 0; poll < 24; poll++)
            {
                using var game = await SendAsync(
                    client,
                    user,
                    HttpMethod.Get,
                    match.Root + "/game",
                    ip: ip);
                Assert.Equal(HttpStatusCode.OK, game.StatusCode);
            }

            for (var poll = 0; poll < 8; poll++)
            {
                using var lobby = await SendAsync(
                    client,
                    user,
                    HttpMethod.Get,
                    match.Root,
                    ip: ip);
                Assert.Equal(HttpStatusCode.OK, lobby.StatusCode);
            }

            for (var poll = 0; poll < 5; poll++)
            {
                using var results = await SendAsync(
                    client,
                    user,
                    HttpMethod.Get,
                    match.Root + "/results",
                    ip: ip);
                Assert.Equal(HttpStatusCode.OK, results.StatusCode);
            }
        }

        for (var poll = 0; poll < 5; poll++)
        {
            using var organizer = await SendAsync(
                client,
                match.Host,
                HttpMethod.Get,
                match.Root + "/organizer",
                ip: ip);
            Assert.Equal(HttpStatusCode.OK, organizer.StatusCode);
        }

        var initial = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            ip);
        using var action = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initial),
            ip);
        Assert.Equal(HttpStatusCode.OK, action.StatusCode);

        foreach (var user in match.Players)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                using var guarded = await SendAsync(
                    client,
                    user,
                    HttpMethod.Post,
                    match.Root + "/game/actions",
                    new { expectedTableRevision = -1 },
                    ip);
                Assert.Equal(HttpStatusCode.BadRequest, guarded.StatusCode);
            }
        }
    }

    [Fact]
    public async Task ReadCooldownUsesVerifiedUserBudgetAndRecovers()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var root = new ApiFactory(teamMatchDeckSeed: 10_620);
        using var factory = Configure(
            root,
            clock,
            new Dictionary<string, string?>
            {
                ["TeamMatch:V2:GameplayReadUserPerMinute"] = "1",
            });
        using var client = factory.CreateClient();
        var ip = "198.51.100.191";
        var match = await StartAsync(client, 2, ip);

        using var first = await SendAsync(
            client,
            match.Host,
            HttpMethod.Get,
            match.Root + "/game",
            ip: ip);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var rejected = await SendAsync(
            client,
            match.Host,
            HttpMethod.Get,
            match.Root + "/game",
            ip: ip);
        AssertRateLimited(rejected, "team-match-v2-read-user");
        Assert.Equal("no-store", rejected.Headers.CacheControl!.ToString());

        clock.Advance(TimeSpan.FromMinutes(1));
        using var recovered = await SendAsync(
            client,
            match.Host,
            HttpMethod.Get,
            match.Root + "/game",
            ip: ip);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Fact]
    public async Task RejectedActionPreservesStateAndCooldownRecovers()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var root = new ApiFactory(teamMatchDeckSeed: 10_620);
        using var factory = Configure(
            root,
            clock,
            new Dictionary<string, string?>
            {
                ["TeamMatch:V2:GameplayActionUserPerMinute"] = "1",
            });
        using var client = factory.CreateClient();
        var ip = "198.51.100.192";
        var match = await StartAsync(client, 2, ip);
        var initial = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            ip);

        using var consumesBudget = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            new { expectedTableRevision = -1 },
            ip);
        Assert.Equal(HttpStatusCode.BadRequest, consumesBudget.StatusCode);

        using var rejected = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initial),
            ip);
        AssertRateLimited(rejected, "team-match-v2-action-user");
        Assert.NotNull(rejected.Headers.RetryAfter);
        var unchanged = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            "198.51.100.193");
        Assert.Equal(initial.Revision, unchanged.Revision);
        Assert.Equal(initial.State.Hand, unchanged.State.Hand);
        Assert.Equal(initial.State.Bids, unchanged.State.Bids);

        clock.Advance(TimeSpan.FromMinutes(1));
        using var recovered = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initial),
            ip);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var advanced = (await recovered.Content.ReadFromJsonAsync<
            TeamMatchGameSnapshotDto>(JsonOptions))!;
        Assert.True(advanced.Revision > initial.Revision);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public async Task AggregateIpGuardRejectsAbuseBeforeAuthentication(
        int humanCount)
    {
        var ip = "198.51.100." + (200 + humanCount);
        using var root = new ApiFactory();
        using var factory = Configure(
            root,
            overrides: new Dictionary<string, string?>
            {
                ["TeamMatch:V2:IngressIpPerMinute"] = "3",
            });
        using var client = factory.CreateClient();

        for (var request = 0; request < 3; request++)
        {
            using var unauthorized = await SendUnauthenticatedAsync(
                client,
                ip);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }

        using var rejected = await SendUnauthenticatedAsync(client, ip);
        AssertRateLimited(rejected, "team-match-v2-ingress-ip");
        Assert.Equal("no-store", rejected.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task StrictInvitationBudgetsRemainSeparateFromGameplay()
    {
        using var root = new ApiFactory();
        using var factory = Configure(
            root,
            overrides: new Dictionary<string, string?>
            {
                ["Multiplayer:V2:RedemptionUserPerMinute"] = "2",
            });
        using var client = factory.CreateClient();
        var user = "strict-redeemer-" + Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var missing = await SendAsync(
                client,
                user,
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                new { pin = "invalid" },
                "198.51.100.211");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using var limited = await SendAsync(
            client,
            user,
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            new { pin = "invalid" },
            "198.51.100.211");
        AssertRateLimited(limited, "multiplayer-v2");
    }

    [Fact]
    public void AggregateConcurrencyGuardIsBoundedWithoutQueueing()
    {
        using var root = new ApiFactory();
        using var factory = Configure(
            root,
            overrides: new Dictionary<string, string?>
            {
                ["TeamMatch:V2:IngressConcurrencyLimit"] = "2",
            });
        var limiter = factory.Services
            .GetRequiredService<TeamMatchV2RateLimiter>();

        using var first = limiter.AcquireIngress("198.51.100.220");
        using var second = limiter.AcquireIngress("198.51.100.221");
        using var rejected = limiter.AcquireIngress("198.51.100.222");

        Assert.True(first.IsAccepted);
        Assert.True(second.IsAccepted);
        Assert.False(rejected.IsAccepted);
        Assert.Equal(
            "team-match-v2-ingress-concurrency",
            rejected.Policy);
        Assert.Equal(TimeSpan.FromSeconds(1), rejected.RetryAfter);
    }

    [Fact]
    public async Task RejectionPreservesCorsAndNoStoreHeaders()
    {
        const string origin =
            "https://preview--belote-bridge-battle.lovable.app";
        using var root = new ApiFactory(corsAllowedOrigin: origin);
        using var factory = Configure(
            root,
            overrides: new Dictionary<string, string?>
            {
                ["TeamMatch:V2:IngressIpPerMinute"] = "1",
            });
        using var client = factory.CreateClient();
        var ip = "198.51.100.223";

        using var first = await SendUnauthenticatedAsync(
            client,
            ip,
            origin);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        using var rejected = await SendUnauthenticatedAsync(
            client,
            ip,
            origin);
        AssertRateLimited(rejected, "team-match-v2-ingress-ip");
        Assert.Equal("no-store", rejected.Headers.CacheControl!.ToString());
        Assert.Equal(
            origin,
            rejected.Headers.GetValues(
                "Access-Control-Allow-Origin").Single());
        Assert.Contains(
            "Retry-After",
            rejected.Headers.GetValues(
                "Access-Control-Expose-Headers").Single(),
            StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<StartedMatch> StartAsync(
        HttpClient client,
        int humanCount,
        string ip)
    {
        var host = $"v2-rate-host-{humanCount}-{Guid.NewGuid():N}";
        using var created = await SendAsync(
            client,
            host,
            HttpMethod.Post,
            BasePath,
            new
            {
                scheduledDeals = 4,
                organizerTable = 1,
                organizerSeat = PlayerPosition.South,
            },
            ip);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var creation = (await created.Content.ReadFromJsonAsync<
            CreateTeamMatchV2Response>(JsonOptions))!;
        var matchRoot = BasePath + "/" + creation.Lobby.MatchId;
        var scenario = new TeamMatchSimulationScenario(
            humanCount,
            4,
            humanCount % 4,
            false,
            10_620);
        var humanSeats = scenario.HumanSeats();
        var players = new List<string> { host };

        for (var index = 1; index < humanSeats.Count; index++)
        {
            var user = host + "-player-" + index;
            var seat = humanSeats[index];
            using var admitted = await SendAsync(
                client,
                user,
                HttpMethod.Post,
                BasePath + "/invitations/redeem",
                new
                {
                    pin = creation.Pin,
                    table = seat.Table,
                    seat = seat.Seat,
                },
                ip);
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            players.Add(user);
        }

        foreach (var seat in AllSeats().Except(
                     humanSeats.Select(address =>
                         (address.Table, address.Seat))))
        {
            using var assigned = await SendAsync(
                client,
                host,
                HttpMethod.Post,
                matchRoot + "/bots",
                new
                {
                    table = seat.Item1,
                    seat = seat.Item2,
                    botProfileId = "skilled",
                },
                ip);
            Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        }

        using var started = await SendAsync(
            client,
            host,
            HttpMethod.Post,
            matchRoot + "/start",
            ip: ip);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        return new StartedMatch(host, players, matchRoot);
    }

    private static async Task<TeamMatchGameSnapshotDto> GetSnapshotAsync(
        HttpClient client,
        string root,
        string user,
        string ip) =>
        (await (await SendAsync(
            client,
            user,
            HttpMethod.Get,
            root + "/game",
            ip: ip)).Content.ReadFromJsonAsync<TeamMatchGameSnapshotDto>(
                JsonOptions))!;

    private static object LegalAction(TeamMatchGameSnapshotDto snapshot)
    {
        Assert.Equal("Bid", snapshot.State.Decision);
        return new
        {
            expectedTableRevision = snapshot.Revision,
            commandId = "v2-rate-" + Guid.NewGuid().ToString("N"),
            action = new
            {
                bid = snapshot.State.AvailableBids[0],
            },
        };
    }

    private static IEnumerable<(int Table, PlayerPosition Seat)> AllSeats() =>
        from table in new[] { 1, 2 }
        from seat in new[]
        {
            PlayerPosition.South,
            PlayerPosition.East,
            PlayerPosition.North,
            PlayerPosition.West,
        }
        select (table, seat);

    private static WebApplicationFactory<Program> Configure(
        ApiFactory root,
        TimeProvider? clock = null,
        Dictionary<string, string?>? overrides = null) =>
        root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["TeamMatch:V2:Enabled"] = "true",
                    ["TeamMatch:Maintenance:Enabled"] = "true",
                    ["TeamMatch:Maintenance:Interval"] = "01:00:00",
                    ["LobbyInvitations:CurrentKeyId"] = "test",
                    ["LobbyInvitations:Keys:test"] = InvitationKey,
                };
                if (overrides is not null)
                {
                    foreach (var item in overrides)
                    {
                        values[item.Key] = item.Value;
                    }
                }

                configuration.AddInMemoryCollection(values);
            });
            if (clock is not null)
            {
                builder.ConfigureTestServices(services =>
                    services.Replace(ServiceDescriptor.Singleton(clock)));
            }
        });

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        string user,
        HttpMethod method,
        string path,
        object? body = null,
        string? ip = null)
    {
        using var request = ApiFactory.CreateAuthenticatedRequest(
            method,
            path,
            ApiFactory.CreateAccessToken(user));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        if (ip is not null)
        {
            request.Headers.Add("X-Test-Client-Ip", ip);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendUnauthenticatedAsync(
        HttpClient client,
        string ip,
        string? origin = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BasePath + "/missing");
        request.Headers.Add("X-Test-Client-Ip", ip);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await client.SendAsync(request);
    }

    private static void AssertRateLimited(
        HttpResponseMessage response,
        string policy)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(
            policy,
            response.Headers.GetValues(
                RateLimitDiagnostics.PolicyHeader).Single());
        Assert.NotNull(response.Headers.RetryAfter);
    }

    private sealed record StartedMatch(
        string Host,
        IReadOnlyList<string> Players,
        string Root);
}
