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

public sealed class TeamMatchV2RateLimitInvestigationTests
{
    private const string BasePath = "/api/team-matches/v2";

    private const string InvitationKey =
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private const string SharedIp = "198.51.100.140";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };

    [Theory]
    [InlineData(2, 60)]
    [InlineData(8, 111)]
    public async Task DefaultSharedIpBudgetBoundsRealisticV2PollingAndGameplay(
        int humanCount,
        int pollingRequests)
    {
        using var root = new ApiFactory(
            useProductionRateLimit: true,
            teamMatchDeckSeed: 10_620);
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var match = await StartAsync(client, humanCount, SharedIp);
        var initialSnapshot = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            "198.51.100.150");

        for (var request = 0; request < pollingRequests; request++)
        {
            var user = match.Players[request % match.Players.Count];
            using var poll = await SendAsync(
                client,
                user,
                HttpMethod.Get,
                match.Root + "/game",
                ip: SharedIp);
            Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
        }

        var remainingSharedIpBudget = 120 - 9 - pollingRequests;
        for (var request = 0; request < remainingSharedIpBudget; request++)
        {
            using var action = await SendAsync(
                client,
                match.Host,
                HttpMethod.Post,
                match.Root + "/game/actions",
                new { expectedTableRevision = initialSnapshot.Revision },
                SharedIp);
            Assert.Equal(HttpStatusCode.BadRequest, action.StatusCode);
        }

        using var rejected = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initialSnapshot),
            SharedIp);
        AssertRateLimited(rejected, "legacy-ip");

        var after = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            "198.51.100.151");
        Assert.Equal(initialSnapshot.Revision, after.Revision);
        Assert.Equal(initialSnapshot.State.Hand, after.State.Hand);
        Assert.Equal(initialSnapshot.State.Bids, after.State.Bids);
    }

    [Fact]
    public async Task V2MutationCooldownReturnsRetryAfterWithoutChangingState()
    {
        using var root = new ApiFactory(teamMatchDeckSeed: 10_620);
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(
            root,
            clock,
            new Dictionary<string, string?>
            {
                ["Multiplayer:V2:MutationUserPerMinute"] = "1",
            });
        using var client = factory.CreateClient();
        var match = await StartAsync(client, 8, "198.51.100.160");
        var initial = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            "198.51.100.161");

        using var rejected = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initial),
            "198.51.100.160");
        AssertRateLimited(rejected, "multiplayer-v2");
        Assert.InRange(
            rejected.Headers.RetryAfter!.Delta!.Value,
            TimeSpan.FromSeconds(59),
            TimeSpan.FromMinutes(1));

        var unchanged = await GetSnapshotAsync(
            client,
            match.Root,
            match.Host,
            "198.51.100.162");
        Assert.Equal(initial.Revision, unchanged.Revision);
        Assert.Equal(initial.State.Hand, unchanged.State.Hand);

        clock.Advance(TimeSpan.FromMinutes(1));
        using var accepted = await SendAsync(
            client,
            match.Host,
            HttpMethod.Post,
            match.Root + "/game/actions",
            LegalAction(initial),
            "198.51.100.160");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var advanced = (await accepted.Content.ReadFromJsonAsync<
            TeamMatchGameSnapshotDto>(JsonOptions))!;
        Assert.True(advanced.Revision > initial.Revision);
    }

    [Fact]
    public async Task AnonymousV2TrafficDoesNotReachEitherAuthenticatedV2Budget()
    {
        using var root = new ApiFactory(useProductionRateLimit: true);
        using var factory = Configure(root);
        using var client = factory.CreateClient();

        for (var request = 0; request < 121; request++)
        {
            using var response = await client.SendAsync(
                new HttpRequestMessage(
                    HttpMethod.Get,
                    BasePath + "/missing")
                {
                    Headers =
                    {
                        { "X-Test-Client-Ip", "198.51.100.170" },
                    },
                });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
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
        var root = BasePath + "/" + creation.Lobby.MatchId;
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
                root + "/bots",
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
            root + "/start",
            ip: ip);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        return new StartedMatch(host, players, root);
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
            commandId = "rate-limit-legal-" + Guid.NewGuid().ToString("N"),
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
