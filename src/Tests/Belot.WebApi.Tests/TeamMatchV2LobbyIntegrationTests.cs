namespace Belot.WebApi.Tests;

using System.Net;
using System.Text;
using System.Text.Json;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Npgsql;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class TeamMatchV2LobbyIntegrationTests
{
    private const string BasePath = "/api/team-matches/v2";
    private const string InvitationKey =
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    [Fact]
    public async Task DisabledAuthenticationAndMaintenanceRequirementsAreEnforced()
    {
        using var disabled = new ApiFactory();
        using var disabledClient = disabled.CreateClient();
        var hidden = await disabledClient.PostAsync(BasePath, null);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal("no-store", hidden.Headers.CacheControl!.ToString());
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await disabledClient.GetAsync(
                BasePath + "/invitations")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await disabledClient.GetAsync(
                BasePath + "/missing/game")).StatusCode);

        using var root = new ApiFactory();
        using var enabled = Configure(root);
        using var client = enabled.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsync(BasePath, null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.GetAsync(BasePath + "/anything")).StatusCode);

        using var noMaintenanceRoot = new ApiFactory();
        using var noMaintenance = Configure(
            noMaintenanceRoot,
            new Dictionary<string, string?>
            {
                ["TeamMatch:Maintenance:Enabled"] = "false",
            });
        Assert.ThrowsAny<Exception>(() => noMaintenance.CreateClient());
    }

    [Fact]
    public async Task InMemoryHttpContractIsPrivateMemberScopedAndCredentialSafe()
    {
        using var root = new ApiFactory(
            profileDisplayNameProvider: ProfileNames());
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        Assert.IsType<InMemoryLobbyInvitationRegistry>(
            factory.Services.GetRequiredService<
                ILobbyInvitationRegistry>());
        Assert.IsType<InMemoryMultiplayerRoomRepository>(
            factory.Services.GetRequiredService<
                IMultiplayerPrestartRepository>());

        var creation = await SendAsync(
            client,
            "host",
            HttpMethod.Post,
            BasePath,
            """{"scheduledDeals":6,"organizerTable":2,"organizerSeat":"East"}""");
        Assert.Equal(HttpStatusCode.Created, creation.StatusCode);
        Assert.Equal("no-store", creation.Headers.CacheControl!.ToString());
        var created = JsonDocument.Parse(
            await creation.Content.ReadAsStringAsync()).RootElement;
        var lobby = created.GetProperty("lobby");
        var matchId = lobby.GetProperty("matchId").GetString()!;
        var pin = created.GetProperty("pin").GetString()!;
        var linkToken = created.GetProperty("linkToken").GetString()!;
        Assert.Equal(BasePath + "/" + matchId, creation.Headers.Location!.ToString());
        Assert.DoesNotContain(
            "invitationId",
            created.GetRawText(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "userId",
            created.GetRawText(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, lobby.GetProperty("yourSeat").GetProperty("table").GetInt32());
        Assert.Equal("East", lobby.GetProperty("yourSeat").GetProperty("seat").GetString());

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "outsider",
                HttpMethod.Get,
                BasePath + "/" + matchId)).StatusCode);

        var previewResponse = await SendAsync(
            client,
            "guest",
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            JsonSerializer.Serialize(new { pin }));
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        Assert.Equal(
            "no-store",
            previewResponse.Headers.CacheControl!.ToString());
        var previewText = await previewResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(pin, previewText, StringComparison.Ordinal);
        Assert.DoesNotContain(linkToken, previewText, StringComparison.Ordinal);
        Assert.DoesNotContain("host", previewText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "userId",
            previewText,
            StringComparison.OrdinalIgnoreCase);
        var preview = JsonDocument.Parse(previewText).RootElement;
        Assert.Equal(7, preview.GetProperty("selectableSeats").GetArrayLength());
        Assert.Equal(matchId, preview.GetProperty("matchId").GetString());

        var admittedResponse = await SendAsync(
            client,
            "guest",
            HttpMethod.Post,
            BasePath + "/invitations/redeem",
            JsonSerializer.Serialize(new
            {
                linkToken,
                table = 1,
                seat = PlayerPosition.North,
            }));
        Assert.Equal(HttpStatusCode.OK, admittedResponse.StatusCode);
        var admittedText = await admittedResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(pin, admittedText, StringComparison.Ordinal);
        Assert.DoesNotContain(linkToken, admittedText, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "userId",
            admittedText,
            StringComparison.OrdinalIgnoreCase);
        var admitted = JsonDocument.Parse(admittedText).RootElement;
        Assert.Equal(1, admitted.GetProperty("yourSeat").GetProperty("table").GetInt32());
        Assert.Equal(
            "North",
            admitted.GetProperty("yourSeat").GetProperty("seat").GetString());
        Assert.Equal(
            "Guest display",
            admitted.GetProperty("seats")
                .EnumerateArray()
                .Single(seat =>
                    seat.GetProperty("table").GetInt32() == 1
                    && seat.GetProperty("seat").GetString() == "North")
                .GetProperty("displayName")
                .GetString());

        var memberGet = await SendAsync(
            client,
            "guest",
            HttpMethod.Get,
            BasePath + "/" + matchId);
        Assert.Equal(HttpStatusCode.OK, memberGet.StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "bypass",
                HttpMethod.Post,
                "/api/team-matches/" + matchId + "/join",
                JsonSerializer.Serialize(new
                {
                    invitationCode = pin,
                    table = 1,
                    seat = PlayerPosition.West,
                }))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "bypass",
                HttpMethod.Get,
                BasePath + "/" + matchId)).StatusCode);
    }

    [Fact]
    public async Task LobbyGetRejectsEveryNonRegistryManagedV2OrUnauthorizedMatch()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var rooms = factory.Services
            .GetRequiredService<TeamMatchLobbyService>();
        var legacy = rooms.Create(
            "legacy-host",
            new CreateTeamMatchRequest());
        var unmanagedV2 = rooms.CreateV2(
            "unmanaged-v2-host",
            new CreateTeamMatchRequest());
        var managed = await SendAsync(
            client,
            "managed-host",
            HttpMethod.Post,
            BasePath);
        var managedId = JsonDocument.Parse(
                await managed.Content.ReadAsStringAsync())
            .RootElement
            .GetProperty("lobby")
            .GetProperty("matchId")
            .GetString()!;

        var responses = await Task.WhenAll(
            SendAsync(
                client,
                "legacy-host",
                HttpMethod.Get,
                BasePath + "/" + legacy.Lobby!.MatchId),
            SendAsync(
                client,
                "unmanaged-v2-host",
                HttpMethod.Get,
                BasePath + "/" + unmanagedV2.Lobby!.MatchId),
            SendAsync(
                client,
                "missing-user",
                HttpMethod.Get,
                BasePath + "/missing"),
            SendAsync(
                client,
                "outsider",
                HttpMethod.Get,
                BasePath + "/" + managedId));

        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        var bodies = await Task.WhenAll(
            responses.Select(response =>
                response.Content.ReadAsStringAsync()));
        Assert.All(
            bodies.Skip(1),
            body => Assert.Equal(bodies[0], body));
    }

    [Fact]
    public async Task CredentialValidationUsesExactlyOneNonNullRawValue()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var creation = await SendAsync(
            client,
            "credential-host",
            HttpMethod.Post,
            BasePath);
        var created = JsonDocument.Parse(
            await creation.Content.ReadAsStringAsync()).RootElement;
        var pin = created.GetProperty("pin").GetString()!;

        foreach (var request in new[]
                 {
                     """{"pin":""}""",
                     """{"pin":"   "}""",
                     JsonSerializer.Serialize(new { pin = " " + pin }),
                 })
        {
            var response = await SendAsync(
                client,
                Guid.NewGuid().ToString("N"),
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        foreach (var request in new[]
                 {
                     """{}""",
                     """{"pin":null}""",
                     """{"pin":"invalid","linkToken":" "}""",
                 })
        {
            var response = await SendAsync(
                client,
                Guid.NewGuid().ToString("N"),
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task WaitingControlsAreMemberScopedAndCannotUseLegacyRoutes()
    {
        using var root = new ApiFactory(
            profileDisplayNameProvider: ProfileNames());
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(root, clock: clock);
        using var client = factory.CreateClient();
        var (matchId, pin, _) = await CreateAsync(
            client,
            "controls-host");
        var path = BasePath + "/" + matchId;
        var legacyPath = "/api/team-matches/" + matchId;

        var initial = JsonDocument.Parse(
            await (await SendAsync(
                client,
                "controls-host",
                HttpMethod.Get,
                path)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            "Waiting",
            initial.GetProperty("lifecycleState").GetString());
        Assert.Equal(
            clock.GetUtcNow() + TeamMatchLobbyService.WaitingLifetime,
            initial.GetProperty("waitingDeadlineAt").GetDateTimeOffset());

        foreach (var control in new[]
                 {
                     "/seat",
                     "/bots",
                     "/reservations",
                     "/invitations/rotate",
                     "/start",
                     "/cancel",
                 })
        {
            var response = await SendAsync(
                client,
                "outsider",
                HttpMethod.Post,
                path + control);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "controls-guest",
                HttpMethod.Post,
                BasePath + "/invitations/redeem",
                JsonSerializer.Serialize(new
                {
                    pin,
                    table = 1,
                    seat = PlayerPosition.East,
                }))).StatusCode);
        var moved = await SendAsync(
            client,
            "controls-guest",
            HttpMethod.Post,
            path + "/seat",
            """{"table":2,"seat":"North"}""");
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(
            2,
            JsonDocument.Parse(await moved.Content.ReadAsStringAsync())
                .RootElement
                .GetProperty("yourSeat")
                .GetProperty("table")
                .GetInt32());

        foreach (var control in new[]
                 {
                     "/bots",
                     "/reservations",
                     "/invitations/rotate",
                     "/start",
                     "/cancel",
                 })
        {
            Assert.Equal(
                HttpStatusCode.Forbidden,
                (await SendAsync(
                    client,
                    "controls-guest",
                    HttpMethod.Post,
                    path + control,
                    control is "/bots" or "/reservations"
                        ? "{}"
                        : null)).StatusCode);
        }

        var legacyRequests = new[]
        {
            (HttpMethod.Get, legacyPath, null),
            (HttpMethod.Post, legacyPath + "/join",
                JsonSerializer.Serialize(new
                {
                    invitationCode = pin,
                    table = 2,
                    seat = PlayerPosition.West,
                })),
            (HttpMethod.Post, legacyPath + "/seat",
                """{"table":1,"seat":"West"}"""),
            (HttpMethod.Post, legacyPath + "/bots",
                """{"table":1,"seat":"East","botProfileId":"random"}"""),
            (HttpMethod.Post, legacyPath + "/reservations",
                """{"table":2,"seat":"West","reservedUserId":"named"}"""),
            (HttpMethod.Post, legacyPath + "/invitations/rotate", null),
            (HttpMethod.Post, legacyPath + "/start", null),
        };
        foreach (var (method, requestPath, body) in legacyRequests)
        {
            var response = await SendAsync(
                client,
                "controls-host",
                method,
                requestPath,
                body);
            var missing = await SendAsync(
                client,
                "controls-host",
                method,
                requestPath.Replace(
                    matchId,
                    "missing-match",
                    StringComparison.Ordinal),
                body);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(
                await missing.Content.ReadAsStringAsync(),
                await response.Content.ReadAsStringAsync());
        }

        var legacyHostRequests = new[]
        {
            (HttpMethod.Get, legacyPath + "/notices", null),
            (HttpMethod.Get, legacyPath + "/organizer", null),
            (HttpMethod.Get, legacyPath + "/results", null),
            (HttpMethod.Get, legacyPath + "/game", null),
            (HttpMethod.Post, legacyPath + "/invitations/id/accept", null),
            (HttpMethod.Post, legacyPath + "/reports", "{}"),
            (HttpMethod.Post, legacyPath + "/organizer/kick", "{}"),
            (HttpMethod.Post,
                legacyPath + "/organizer/invite-replacement",
                "{}"),
            (HttpMethod.Post,
                legacyPath + "/organizer/assign-replacement-bot",
                "{}"),
            (HttpMethod.Post, legacyPath + "/game/actions", "{}"),
            (HttpMethod.Post, legacyPath + "/game/bots/resume", "{}"),
        };
        foreach (var (method, requestPath, body) in legacyHostRequests)
        {
            var response = await SendAsync(
                client,
                "outsider",
                method,
                requestPath,
                body);
            var missing = await SendAsync(
                client,
                "outsider",
                method,
                requestPath.Replace(
                    matchId,
                    "missing-match",
                    StringComparison.Ordinal),
                body);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(
                await missing.Content.ReadAsStringAsync(),
                await response.Content.ReadAsStringAsync());
        }

        var legacy = await SendAsync(
            client,
            "legacy-host",
            HttpMethod.Post,
            "/api/team-matches");
        var legacyId = JsonDocument.Parse(
            await legacy.Content.ReadAsStringAsync()).RootElement
            .GetProperty("lobby")
            .GetProperty("matchId")
            .GetString()!;
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "legacy-host",
                HttpMethod.Post,
                "/api/team-matches/" + legacyId + "/seat",
                """{"table":1,"seat":"East"}""")).StatusCode);

        var reserved = await SendAsync(
            client,
            "controls-host",
            HttpMethod.Post,
            path + "/reservations",
            """{"table":2,"seat":"West","reservedUserId":"reserved-user"}""");
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        var reservedText = await reserved.Content.ReadAsStringAsync();
        Assert.DoesNotContain(
            "reserved-user",
            reservedText,
            StringComparison.Ordinal);
        Assert.True(JsonDocument.Parse(reservedText).RootElement
            .GetProperty("seats")
            .EnumerateArray()
            .Single(seat =>
                seat.GetProperty("table").GetInt32() == 2
                && seat.GetProperty("seat").GetString() == "West")
            .GetProperty("isReserved")
            .GetBoolean());

        clock.Advance(TeamMatchLobbyService.WaitingLifetime);
        var expired = await SendAsync(
            client,
            "controls-host",
            HttpMethod.Get,
            path);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        Assert.Equal(
            "Expired",
            JsonDocument.Parse(await expired.Content.ReadAsStringAsync())
                .RootElement
                .GetProperty("lifecycleState")
                .GetString());
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "controls-host",
                HttpMethod.Post,
                path + "/seat",
                """{"table":1,"seat":"West"}""")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "controls-host",
                HttpMethod.Post,
                path + "/cancel")).StatusCode);
    }

    [Fact]
    public async Task RotationStartAndCancellationUseCoordinatedServices()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var (matchId, pin, linkToken) = await CreateAsync(
            client,
            "lifecycle-host");
        var path = BasePath + "/" + matchId;

        var rotation = await SendAsync(
            client,
            "lifecycle-host",
            HttpMethod.Post,
            path + "/invitations/rotate");
        Assert.Equal(HttpStatusCode.OK, rotation.StatusCode);
        var rotated = JsonDocument.Parse(
            await rotation.Content.ReadAsStringAsync()).RootElement;
        var newPin = rotated.GetProperty("pin").GetString()!;
        var newLinkToken = rotated.GetProperty("linkToken").GetString()!;
        Assert.NotEqual(pin, newPin);
        Assert.NotEqual(linkToken, newLinkToken);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "late",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                JsonSerializer.Serialize(new { pin }))).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "future",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                JsonSerializer.Serialize(new { linkToken = newLinkToken }))).StatusCode);

        foreach (var (table, seat) in BotSeats())
        {
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "lifecycle-host",
                    HttpMethod.Post,
                    path + "/bots",
                    JsonSerializer.Serialize(new
                    {
                        table,
                        seat,
                        botProfileId = "random",
                    }))).StatusCode);
        }

        var started = await SendAsync(
            client,
            "lifecycle-host",
            HttpMethod.Post,
            path + "/start");
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var startedText = await started.Content.ReadAsStringAsync();
        Assert.DoesNotContain(newPin, startedText, StringComparison.Ordinal);
        Assert.DoesNotContain(
            newLinkToken,
            startedText,
            StringComparison.Ordinal);
        var startedLobby = JsonDocument.Parse(startedText).RootElement;
        Assert.Equal(
            "Started",
            startedLobby.GetProperty("lifecycleState").GetString());
        Assert.True(startedLobby.GetProperty("isStarted").GetBoolean());
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "late-started",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                JsonSerializer.Serialize(new { pin = newPin }))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "lifecycle-host",
                HttpMethod.Post,
                path + "/cancel")).StatusCode);

        var (cancelId, cancelPin, _) = await CreateAsync(
            client,
            "cancel-host");
        var cancelPath = BasePath + "/" + cancelId;
        var cancelled = await SendAsync(
            client,
            "cancel-host",
            HttpMethod.Post,
            cancelPath + "/cancel");
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(
            "Cancelled",
            JsonDocument.Parse(await cancelled.Content.ReadAsStringAsync())
                .RootElement
                .GetProperty("lifecycleState")
                .GetString());
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "late-cancelled",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                JsonSerializer.Serialize(new { pin = cancelPin }))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "cancel-host",
                HttpMethod.Post,
                cancelPath + "/bots",
                """{"table":1,"seat":"East","botProfileId":"random"}""")).StatusCode);
    }

    [Fact]
    public async Task NamedInvitationsAndLiveReplacementStayPrivateAndAtomic()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var (matchId, _, _) = await CreateAsync(
            client,
            "replacement-host");
        var path = BasePath + "/" + matchId;

        var reservation = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Post,
            path + "/reservations",
            """{"table":1,"seat":"East","reservedUserId":"named-player"}""");
        Assert.Equal(HttpStatusCode.OK, reservation.StatusCode);
        var reservationText = await reservation.Content.ReadAsStringAsync();
        Assert.DoesNotContain(
            "named-player",
            reservationText,
            StringComparison.Ordinal);

        var inbox = await SendAsync(
            client,
            "named-player",
            HttpMethod.Get,
            BasePath + "/invitations");
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
        var invitation = Assert.Single(JsonDocument.Parse(
            await inbox.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray());
        var invitationId = invitation.GetProperty("invitationId")
            .GetString()!;
        Assert.DoesNotContain(
            "userId",
            invitation.GetRawText(),
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await SendAsync(
                client,
                "wrong-recipient",
                HttpMethod.Post,
                path + "/invitations/" + invitationId + "/accept")).StatusCode);
        var accepted = await SendAsync(
            client,
            "named-player",
            HttpMethod.Post,
            path + "/invitations/" + invitationId + "/accept");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(
            "East",
            JsonDocument.Parse(await accepted.Content.ReadAsStringAsync())
                .RootElement
                .GetProperty("yourSeat")
                .GetProperty("seat")
                .GetString());
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "named-player",
                HttpMethod.Post,
                path + "/invitations/" + invitationId + "/accept")).StatusCode);

        await FillBotsAsync(
            client,
            "replacement-host",
            path,
            (1, PlayerPosition.South),
            (1, PlayerPosition.East));
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Post,
                path + "/start")).StatusCode);
        var original = await SendAsync(
            client,
            "named-player",
            HttpMethod.Get,
            path + "/game");
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        var originalGame = JsonDocument.Parse(
            await original.Content.ReadAsStringAsync()).RootElement;
        var originalHand = originalGame.GetProperty("state")
            .GetProperty("hand")
            .GetRawText();
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Post,
                path + "/reports",
                """{"table":1,"seat":"East","reason":"temporary disconnect"}""")).StatusCode);
        var organizer = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Get,
            path + "/organizer");
        Assert.Equal(HttpStatusCode.OK, organizer.StatusCode);
        var organizerText = await organizer.Content.ReadAsStringAsync();
        Assert.DoesNotContain(
            "\"hand\"",
            organizerText,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(JsonDocument.Parse(organizerText).RootElement
            .GetProperty("reports")
            .EnumerateArray());
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await SendAsync(
                client,
                "named-player",
                HttpMethod.Get,
                path + "/organizer")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "outsider",
                HttpMethod.Get,
                path + "/game")).StatusCode);

        var hostGame = JsonDocument.Parse(
            await (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Get,
                path + "/game")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Post,
                path + "/game/actions",
                JsonSerializer.Serialize(new
                {
                    expectedTableRevision = hostGame
                        .GetProperty("revision")
                        .GetInt64(),
                    commandId = "v2-host-action",
                    action = new
                    {
                        bid = "Pass",
                    },
                }))).StatusCode);

        var kicked = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Post,
            path + "/organizer/kick",
            """{"table":1,"seat":"East"}""");
        Assert.Equal(HttpStatusCode.OK, kicked.StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "named-player",
                HttpMethod.Get,
                path + "/game")).StatusCode);
        var notice = await SendAsync(
            client,
            "named-player",
            HttpMethod.Get,
            path + "/notices");
        Assert.Equal(HttpStatusCode.OK, notice.StatusCode);
        Assert.Single(JsonDocument.Parse(
            await notice.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray());

        var liveInvite = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Post,
            path + "/organizer/invite-replacement",
            """{"table":1,"seat":"East","userId":"replacement-player"}""");
        Assert.Equal(HttpStatusCode.OK, liveInvite.StatusCode);
        var liveInvitation = JsonDocument.Parse(
            await liveInvite.Content.ReadAsStringAsync()).RootElement;
        var liveInvitationId = liveInvitation.GetProperty("invitationId")
            .GetString()!;
        Assert.DoesNotContain(
            "replacement-player",
            liveInvitation.GetRawText(),
            StringComparison.Ordinal);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await SendAsync(
                client,
                "outsider",
                HttpMethod.Post,
                path + "/invitations/"
                    + liveInvitationId
                    + "/accept")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "replacement-player",
                HttpMethod.Post,
                path + "/invitations/"
                    + liveInvitationId
                    + "/accept")).StatusCode);
        var replacementGame = await SendAsync(
            client,
            "replacement-player",
            HttpMethod.Get,
            path + "/game");
        Assert.Equal(HttpStatusCode.OK, replacementGame.StatusCode);
        Assert.Equal(
            originalHand,
            JsonDocument.Parse(await replacementGame.Content.ReadAsStringAsync())
                .RootElement
                .GetProperty("state")
                .GetProperty("hand")
                .GetRawText());
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await SendAsync(
                client,
                "replacement-player",
                HttpMethod.Post,
                path + "/invitations/"
                    + liveInvitationId
                    + "/accept")).StatusCode);

        var botReplacement = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Post,
            path + "/organizer/invite-replacement",
            """{"table":2,"seat":"East","userId":"bot-replacement"}""");
        Assert.Equal(HttpStatusCode.OK, botReplacement.StatusCode);
        var botInvitationId = JsonDocument.Parse(
            await botReplacement.Content.ReadAsStringAsync()).RootElement
            .GetProperty("invitationId")
            .GetString()!;
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "bot-replacement",
                HttpMethod.Post,
                path + "/invitations/" + botInvitationId + "/accept")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "bot-replacement",
                HttpMethod.Get,
                path + "/game")).StatusCode);

        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Post,
                path + "/organizer/kick",
                """{"table":1,"seat":"East"}""")).StatusCode);
        var botAssignment = await SendAsync(
            client,
            "replacement-host",
            HttpMethod.Post,
            path + "/organizer/assign-replacement-bot",
            """{"table":1,"seat":"East","botProfileId":"skilled"}""");
        Assert.Equal(HttpStatusCode.OK, botAssignment.StatusCode);
        var botAssigned = JsonDocument.Parse(
            await botAssignment.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            "skilled",
            botAssigned.GetProperty("seats")
                .EnumerateArray()
                .Single(seat =>
                    seat.GetProperty("table").GetInt32() == 1
                    && seat.GetProperty("seat").GetString() == "East")
                .GetProperty("botProfileId")
                .GetString());
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "replacement-host",
                HttpMethod.Post,
                path + "/game/bots/resume",
                """{"table":1}""")).StatusCode);
    }

    [Fact]
    public async Task CompletedV2MatchRefreshesLobbyLifecycleAndMemberResults()
    {
        using var root = new ApiFactory();
        using var factory = Configure(root);
        using var client = factory.CreateClient();
        var creation = await SendAsync(
            client,
            "results-host",
            HttpMethod.Post,
            BasePath,
            """{"barometerEnabled":false}""");
        Assert.Equal(HttpStatusCode.Created, creation.StatusCode);
        var matchId = JsonDocument.Parse(
            await creation.Content.ReadAsStringAsync()).RootElement
            .GetProperty("lobby")
            .GetProperty("matchId")
            .GetString()!;
        var path = BasePath + "/" + matchId;
        await FillBotsAsync(
            client,
            "results-host",
            path,
            (1, PlayerPosition.South));
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendAsync(
                client,
                "results-host",
                HttpMethod.Post,
                path + "/start")).StatusCode);
        var hiddenResults = await SendAsync(
            client,
            "results-host",
            HttpMethod.Get,
            path + "/results");
        Assert.Equal(HttpStatusCode.OK, hiddenResults.StatusCode);
        var hiddenJson = JsonDocument.Parse(
            await hiddenResults.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            JsonValueKind.Null,
            hiddenJson.GetProperty("team1TotalPoints").ValueKind);
        Assert.Empty(
            hiddenJson.GetProperty("comparedDeals").EnumerateArray());

        var rooms = factory.Services
            .GetRequiredService<TeamMatchLobbyService>();
        await FinishV2MatchAsync(
            rooms,
            matchId,
            "results-host");

        var lobby = await SendAsync(
            client,
            "results-host",
            HttpMethod.Get,
            path);
        Assert.Equal(HttpStatusCode.OK, lobby.StatusCode);
        var lobbyJson = JsonDocument.Parse(
            await lobby.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            "Completed",
            lobbyJson.GetProperty("lifecycleState").GetString());
        Assert.True(lobbyJson.GetProperty("isStarted").GetBoolean());

        var results = await SendAsync(
            client,
            "results-host",
            HttpMethod.Get,
            path + "/results");
        Assert.Equal(HttpStatusCode.OK, results.StatusCode);
        var resultsJson = JsonDocument.Parse(
            await results.Content.ReadAsStringAsync()).RootElement;
        Assert.True(resultsJson.GetProperty(
            "team1TotalPoints").ValueKind
            is not JsonValueKind.Null);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "outsider",
                HttpMethod.Get,
                path + "/results")).StatusCode);
    }

    [Fact]
    public async Task InvalidExpiredAndForeignInvitationsHaveOneUnavailableResponse()
    {
        using var root = new ApiFactory();
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var factory = Configure(root, clock: clock);
        using var client = factory.CreateClient();
        var creation = await SendAsync(
            client,
            "host-invalid",
            HttpMethod.Post,
            BasePath);
        var created = JsonDocument.Parse(
            await creation.Content.ReadAsStringAsync()).RootElement;
        var pin = created.GetProperty("pin").GetString()!;
        var invalid = await SendAsync(
            client,
            "guest-invalid",
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            """{"pin":"invalid"}""");
        var wrongMode = await factory.Services
            .GetRequiredService<ILobbyInvitationRegistry>()
            .IssueAsync(new LobbyInvitationRequest(
                LobbyInvitationMode.Multiplayer,
                "another-room"));
        var foreign = await SendAsync(
            client,
            "guest-invalid",
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            JsonSerializer.Serialize(new { pin = wrongMode.Code }));
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(
            await invalid.Content.ReadAsStringAsync(),
            await foreign.Content.ReadAsStringAsync());

        clock.Advance(TeamMatchLobbyService.WaitingLifetime);
        var expired = await SendAsync(
            client,
            "guest-invalid",
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            JsonSerializer.Serialize(new { pin }));
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
        Assert.Equal(
            await invalid.Content.ReadAsStringAsync(),
            await expired.Content.ReadAsStringAsync());

        var registry = factory.Services
            .GetRequiredService<ILobbyInvitationRegistry>();
        await registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.GetProperty("lobby").GetProperty("matchId").GetString()!,
            LobbyInvitationReleaseReason.Revoked);
        var foreignInvitation = await registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.TeamMatch,
                created.GetProperty("lobby").GetProperty("matchId").GetString()!,
                "foreign-generation",
                new LobbyInvitationLifetimes(
                    TeamMatchLobbyService.WaitingLifetime,
                    null)));
        var foreignGeneration = await SendAsync(
            client,
            "guest-invalid",
            HttpMethod.Post,
            BasePath + "/invitations/preview",
            JsonSerializer.Serialize(new { pin = foreignInvitation.Code }));
        Assert.Equal(HttpStatusCode.NotFound, foreignGeneration.StatusCode);
        Assert.Equal(
            await invalid.Content.ReadAsStringAsync(),
            await foreignGeneration.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StaticOpenApiDocumentsSecureTeamMatchV2Admission()
    {
        using var root = new ApiFactory();
        using var client = root.CreateClient();
        var document = JsonDocument.Parse(
            await client.GetStringAsync("/openapi/v1.json")).RootElement;
        var paths = document.GetProperty("paths");
        var create = paths.GetProperty(BasePath).GetProperty("post");
        Assert.True(create.TryGetProperty("security", out _));
        var preview = paths.GetProperty(
            BasePath + "/invitations/preview").GetProperty("post");
        Assert.True(preview.GetProperty("responses").TryGetProperty(
            "429",
            out _));
        Assert.False(preview.TryGetProperty("parameters", out _));
        Assert.True(preview.TryGetProperty("requestBody", out _));
        var response = paths.GetProperty(BasePath + "/{matchId}")
            .GetProperty("get")
            .GetProperty("responses");
        Assert.True(response.TryGetProperty("404", out _));
        foreach (var action in new[]
                 {
                     "seat",
                     "bots",
                     "reservations",
                     "invitations/rotate",
                     "start",
                     "cancel",
                 })
        {
            var post = paths.GetProperty(
                BasePath + "/{matchId}/" + action)
                .GetProperty("post");
            Assert.True(post.TryGetProperty("security", out _));
            Assert.True(post.GetProperty("responses").TryGetProperty(
                "429",
                out _));
        }

        var lobby = document.GetProperty("components")
            .GetProperty("schemas")
            .GetProperty("TeamMatchV2LobbyResponse")
            .GetProperty("properties");
        Assert.True(lobby.TryGetProperty("lifecycleState", out _));
        Assert.True(lobby.TryGetProperty("waitingDeadlineAt", out _));
        foreach (var path in new[]
                 {
                     BasePath + "/invitations",
                     BasePath
                         + "/{matchId}/invitations/{invitationId}/accept",
                     BasePath + "/{matchId}/notices",
                     BasePath + "/{matchId}/organizer",
                     BasePath + "/{matchId}/results",
                     BasePath + "/{matchId}/reports",
                     BasePath + "/{matchId}/organizer/kick",
                     BasePath + "/{matchId}/organizer/invite-replacement",
                     BasePath
                         + "/{matchId}/organizer/assign-replacement-bot",
                     BasePath + "/{matchId}/game",
                     BasePath + "/{matchId}/game/actions",
                     BasePath + "/{matchId}/game/bots/resume",
                 })
        {
            var operation = paths.GetProperty(path)
                .EnumerateObject()
                .Single();
            Assert.True(operation.Value.TryGetProperty(
                "security",
                out _));
            if (operation.NameEquals("post"))
            {
                Assert.True(operation.Value.GetProperty("responses")
                    .TryGetProperty("429", out _));
            }
        }

        var documentedOperations = paths.EnumerateObject()
            .Where(path =>
                path.Name.StartsWith(
                    BasePath,
                    StringComparison.Ordinal))
            .SelectMany(path =>
                path.Value.EnumerateObject()
                    .Select(operation =>
                        operation.Name.ToUpperInvariant()
                        + " "
                        + path.Name))
            .ToHashSet(StringComparer.Ordinal);
        var actualOperations = root.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint =>
                endpoint.RoutePattern.RawText is not null
                && endpoint.RoutePattern.RawText.StartsWith(
                    BasePath,
                    StringComparison.Ordinal))
            .SelectMany(endpoint =>
                endpoint.Metadata
                    .GetMetadata<HttpMethodMetadata>()!
                    .HttpMethods
                    .Select(method =>
                        method + " "
                        + endpoint.RoutePattern.RawText.TrimEnd('/')))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(documentedOperations, actualOperations);
        Assert.DoesNotContain(
            documentedOperations,
            operation => operation.Contains(
                BasePath + "/lobbies",
                StringComparison.Ordinal));
        Assert.DoesNotContain(
            documentedOperations,
            operation => operation.Contains(
                "/invitations/admit",
                StringComparison.Ordinal));

        using var authRoot = new ApiFactory();
        using var authFactory = Configure(authRoot);
        using var authClient = authFactory.CreateClient();
        foreach (var operation in documentedOperations)
        {
            var separator = operation.IndexOf(' ');
            var method = new HttpMethod(
                operation[..separator]);
            var path = operation[(separator + 1)..]
                .Replace(
                    "{matchId}",
                    "missing-match",
                    StringComparison.Ordinal)
                .Replace(
                    "{invitationId}",
                    "missing-invitation",
                    StringComparison.Ordinal);
            using var request = new HttpRequestMessage(
                method,
                path);
            using var unauthorized = await authClient.SendAsync(
                request);
            Assert.Equal(
                HttpStatusCode.Unauthorized,
                unauthorized.StatusCode);
            Assert.Equal(
                "no-store",
                unauthorized.Headers.CacheControl!.ToString());
        }
    }

    [Fact]
    public async Task GuessingBudgetIsSharedAcrossBothGameModes()
    {
        using var root = new ApiFactory();
        using var factory = Configure(
            root,
            new Dictionary<string, string?>
            {
                ["Multiplayer:V2:Enabled"] = "true",
                ["Multiplayer:Maintenance:Enabled"] = "true",
                ["Multiplayer:V2:RedemptionUserPerMinute"] = "2",
                ["Multiplayer:V2:RedemptionIpPerMinute"] = "100",
            });
        using var client = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "guess",
                HttpMethod.Post,
                "/api/multiplayer/v2/lobbies/redeem",
                """{"pin":"invalid"}""",
                "10.0.0.4")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                client,
                "guess",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                """{"linkToken":"invalid"}""",
                "10.0.0.4")).StatusCode);
        var limited = await SendAsync(
            client,
            "guess",
            HttpMethod.Post,
            BasePath + "/invitations/redeem",
            """{"pin":"invalid","table":1,"seat":"East"}""",
            "10.0.0.5");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);

        using var ipRoot = new ApiFactory();
        using var ipFactory = Configure(
            ipRoot,
            new Dictionary<string, string?>
            {
                ["Multiplayer:V2:Enabled"] = "true",
                ["Multiplayer:Maintenance:Enabled"] = "true",
                ["Multiplayer:V2:RedemptionIpPerMinute"] = "2",
                ["Multiplayer:V2:RedemptionUserPerMinute"] = "100",
            });
        using var ipClient = ipFactory.CreateClient();
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                ipClient,
                "ip-a",
                HttpMethod.Post,
                "/api/multiplayer/v2/lobbies/redeem",
                """{"pin":"invalid"}""",
                "10.0.0.9")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await SendAsync(
                ipClient,
                "ip-b",
                HttpMethod.Post,
                BasePath + "/invitations/preview",
                """{"linkToken":"invalid"}""",
                "10.0.0.9")).StatusCode);
        var ipLimited = await SendAsync(
            ipClient,
            "ip-c",
            HttpMethod.Post,
            BasePath + "/invitations/redeem",
            """{"pin":"invalid","table":1,"seat":"East"}""",
            "10.0.0.9");
        Assert.Equal(HttpStatusCode.TooManyRequests, ipLimited.StatusCode);
        Assert.NotNull(ipLimited.Headers.RetryAfter);
    }

    [MultiplayerPrestartRepositoryTests.PostgresPrestartFact]
    public async Task DisposablePostgresProviderSupportsTheSameHttpContract()
    {
        var connectionString = Environment.GetEnvironmentVariable(
            MultiplayerPrestartRepositoryTests.PostgresPrestartFactAttribute
                .ConnectionStringEnvironmentVariable)!;
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Host is not ("localhost" or "127.0.0.1" or "::1")
            || string.IsNullOrEmpty(builder.Database)
            || !builder.Database.StartsWith(
                "belot_test_",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Tests require a disposable loopback belot_test_ database.");
        }

        var databaseName = "belot_test_team_v2_"
            + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        await CreateDatabaseAsync(admin, databaseName);
        try
        {
            builder.Database = databaseName;
            await MigrateAsync(builder.ConnectionString);
            using var root = new ApiFactory(
                multiplayerConnectionString: builder.ConnectionString);
            using var factory = Configure(
                root,
                new Dictionary<string, string?>
                {
                    ["Multiplayer:PostgresConnectionString"] =
                        builder.ConnectionString,
                })
                .WithWebHostBuilder(web =>
                    web.ConfigureTestServices(services =>
                    {
                        var postgres = builder.ConnectionString;
                        services.RemoveAll<NpgsqlDataSource>();
                        services.RemoveAll<ILobbyInvitationRegistry>();
                        services.RemoveAll<
                            IMultiplayerRoomRepository>();
                        services.RemoveAll<
                            IMultiplayerPrestartRepository>();
                        services.RemoveAll<
                            InMemoryMultiplayerRoomRepository>();
                        services.RemoveAll<
                            PostgresMultiplayerRoomRepository>();
                        services.AddSingleton(
                            _ => NpgsqlDataSource.Create(postgres));
                        services.AddSingleton<
                            PostgresMultiplayerRoomRepository>();
                        services.AddSingleton<
                            IMultiplayerRoomRepository>(
                            provider => provider.GetRequiredService<
                                PostgresMultiplayerRoomRepository>());
                        services.AddSingleton<
                            IMultiplayerPrestartRepository>(
                            provider => provider.GetRequiredService<
                                PostgresMultiplayerRoomRepository>());
                        services.AddSingleton<ILobbyInvitationRegistry>(
                            provider =>
                            {
                                var settings =
                                    LobbyInvitationSettings.Create(
                                        provider.GetRequiredService<
                                            IOptions<
                                                LobbyInvitationOptions>>()
                                            .Value);
                                return new PostgresLobbyInvitationRegistry(
                                    provider.GetRequiredService<
                                        NpgsqlDataSource>(),
                                    settings,
                                    provider.GetRequiredService<
                                            TimeProvider>()
                                        .GetUtcNow,
                                    provider.GetRequiredService<
                                        ILobbyInvitationRandom>(),
                                    logger: provider.GetRequiredService<
                                        Microsoft.Extensions.Logging
                                            .ILogger<
                                                PostgresLobbyInvitationRegistry>>());
                            });
                    }));
            using var client = factory.CreateClient();
            var creation = await SendAsync(
                client,
                "postgres-host",
                HttpMethod.Post,
                BasePath);
            Assert.Equal(HttpStatusCode.Created, creation.StatusCode);
            var created = JsonDocument.Parse(
                await creation.Content.ReadAsStringAsync()).RootElement;
            var matchId = created.GetProperty("lobby")
                .GetProperty("matchId").GetString()!;
            var pin = created.GetProperty("pin").GetString()!;
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-guest",
                    HttpMethod.Post,
                    BasePath + "/invitations/preview",
                    JsonSerializer.Serialize(new { pin }))).StatusCode);
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-guest",
                    HttpMethod.Post,
                    BasePath + "/invitations/redeem",
                    JsonSerializer.Serialize(new
                    {
                        pin,
                        table = 2,
                        seat = PlayerPosition.West,
                    }))).StatusCode);
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-guest",
                    HttpMethod.Get,
                    BasePath + "/" + matchId)).StatusCode);
            Assert.IsType<PostgresLobbyInvitationRegistry>(
                factory.Services.GetRequiredService<ILobbyInvitationRegistry>());
            Assert.IsType<PostgresMultiplayerRoomRepository>(
                factory.Services.GetRequiredService<
                    IMultiplayerPrestartRepository>());
            var postgresPath = BasePath + "/" + matchId;
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-host",
                    HttpMethod.Post,
                    postgresPath + "/reservations",
                    """{"table":1,"seat":"East","reservedUserId":"postgres-named"}""")).StatusCode);
            var namedInbox = await SendAsync(
                client,
                "postgres-named",
                HttpMethod.Get,
                BasePath + "/invitations");
            Assert.Equal(HttpStatusCode.OK, namedInbox.StatusCode);
            var namedInvitationId = Assert.Single(
                JsonDocument.Parse(
                    await namedInbox.Content.ReadAsStringAsync()).RootElement
                    .EnumerateArray())
                .GetProperty("invitationId")
                .GetString()!;
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-named",
                    HttpMethod.Post,
                    postgresPath
                        + "/invitations/"
                        + namedInvitationId
                        + "/accept")).StatusCode);
            var rotated = await SendAsync(
                client,
                "postgres-host",
                HttpMethod.Post,
                postgresPath + "/invitations/rotate");
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
            foreach (var (table, seat) in BotSeats()
                         .Where(address =>
                             address
                                 != (1, PlayerPosition.East)
                             && address
                                 != (2, PlayerPosition.West)))
            {
                Assert.Equal(
                    HttpStatusCode.OK,
                    (await SendAsync(
                        client,
                        "postgres-host",
                        HttpMethod.Post,
                        postgresPath + "/bots",
                        JsonSerializer.Serialize(new
                        {
                            table,
                            seat,
                            botProfileId = "random",
                        }))).StatusCode);
            }

            var started = await SendAsync(
                client,
                "postgres-host",
                HttpMethod.Post,
                postgresPath + "/start");
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            Assert.Equal(
                "Started",
                JsonDocument.Parse(await started.Content.ReadAsStringAsync())
                    .RootElement
                    .GetProperty("lifecycleState")
                    .GetString());

            var (cancelId, _, _) = await CreateAsync(
                client,
                "postgres-cancel-host");
            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    "postgres-cancel-host",
                    HttpMethod.Post,
                    BasePath + "/" + cancelId + "/cancel")).StatusCode);
        }
        finally
        {
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE \"{databaseName}\" WITH (FORCE);",
                admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static WebApplicationFactory<Program> Configure(
        ApiFactory root,
        Dictionary<string, string?>? overrides = null,
        TimeProvider? clock = null) =>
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
        string? json = null,
        string? ip = null)
    {
        using var request = ApiFactory.CreateAuthenticatedRequest(
            method,
            path,
            ApiFactory.CreateAccessToken(user));
        if (json is not null)
        {
            request.Content = new StringContent(
                json,
                Encoding.UTF8,
                "application/json");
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

    private static async Task<(string MatchId, string Pin, string LinkToken)>
        CreateAsync(
            HttpClient client,
            string host)
    {
        var response = await SendAsync(
            client,
            host,
            HttpMethod.Post,
            BasePath);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync()).RootElement;
        return (
            document.GetProperty("lobby").GetProperty("matchId").GetString()!,
            document.GetProperty("pin").GetString()!,
            document.GetProperty("linkToken").GetString()!);
    }

    private static async Task FillBotsAsync(
        HttpClient client,
        string host,
        string path,
        params (int Table, PlayerPosition Seat)[] humanSeats)
    {
        foreach (var (table, seat) in BotSeats())
        {
            if (humanSeats.Contains((table, seat)))
            {
                continue;
            }

            Assert.Equal(
                HttpStatusCode.OK,
                (await SendAsync(
                    client,
                    host,
                    HttpMethod.Post,
                    path + "/bots",
                    JsonSerializer.Serialize(new
                    {
                        table,
                        seat,
                        botProfileId = "random",
                    }))).StatusCode);
        }
    }

    private static async Task FinishV2MatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string host)
    {
        for (var step = 0; step < 20000; step++)
        {
            var coordinator = rooms.GetCoordinatorForAudit(matchId);
            if (coordinator?.IsFinished == true)
            {
                rooms.GetLifecycleStateForAudit(matchId);
                return;
            }

            var bot = rooms.TryAcquireBotDecision();
            if (bot is not null)
            {
                Assert.Equal(
                    TeamMatchBotCommitResult.Accepted,
                    rooms.TryCommitBotDecision(
                        bot,
                        bot.Player.Decide(bot.View)));
                continue;
            }

            var snapshot = rooms.GetPrivateGame(
                matchId,
                host).Game;
            if (snapshot is not null
                && !snapshot.State.IsFinished
                && string.Equals(
                    snapshot.State.ToMove,
                    snapshot.YourSeat.ToString(),
                    StringComparison.Ordinal))
            {
                var action = snapshot.State.Decision switch
                {
                    "Bid" => new GameActionRequest
                    {
                        Bid = snapshot.State.AvailableBids[0],
                    },
                    "Announce" => new GameActionRequest
                    {
                        Announces = Array.Empty<AnnounceRequest>(),
                    },
                    "PlayCard" => new GameActionRequest
                    {
                        Card = snapshot.State.PlayableCards[0],
                    },
                    _ => throw new InvalidOperationException(
                        "Unexpected Team Match decision."),
                };
                Assert.Equal(
                    TeamMatchLobbyStatus.Success,
                    rooms.SubmitHumanAction(
                        matchId,
                        host,
                        new TeamMatchHumanActionRequest(
                            snapshot.Revision,
                            Guid.NewGuid().ToString("N"),
                            action)).Status);
                continue;
            }

            await Task.Delay(5);
        }

        Assert.Fail("The Team Match did not finish.");
    }

    private static IEnumerable<(int Table, PlayerPosition Seat)> BotSeats()
    {
        for (var table = 1; table <= 2; table++)
        {
            foreach (var seat in new[]
                     {
                         PlayerPosition.South,
                         PlayerPosition.East,
                         PlayerPosition.North,
                         PlayerPosition.West,
                     })
            {
                if (table == 1 && seat == PlayerPosition.South)
                {
                    continue;
                }

                yield return (table, seat);
            }
        }
    }

    private static async Task CreateDatabaseAsync(
        NpgsqlConnection admin,
        string databaseName)
    {
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(
            $"CREATE DATABASE \"{databaseName}\";",
            admin);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private static async Task MigrateAsync(string connectionString)
    {
        await using var dataSource = NpgsqlDataSource.Create(
            connectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var roles = new NpgsqlCommand(
            """
            DO $roles$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN CREATE ROLE authenticated NOLOGIN; END IF;
            END $roles$;
            """,
            connection))
        {
            await roles.ExecuteNonQueryAsync();
        }

        foreach (var file in Directory.GetFiles(
                     Path.Combine(AppContext.BaseDirectory, "Migrations"),
                     "*.sql")
                 .OrderBy(path => path, StringComparer.Ordinal))
        {
            var sql = await File.ReadAllTextAsync(file);
#pragma warning disable CA2100
            await using var migration = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            await migration.ExecuteNonQueryAsync();
        }
    }
}
