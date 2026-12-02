namespace Belot.WebApi.Tests;

using System.Reflection;
using System.Text.Json;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchInvitationAdmissionTests
{
    [Fact]
    public async Task PinAndLinkAreReusableAndPreviewDoesNotReserveOrDisclosePrivateState()
    {
        var fixture = new Fixture();
        var created = await fixture.CreateAsync("host-user");
        var matchId = created.Lobby!.MatchId;
        var pin = created.Invitation!.Code!;
        var link = created.Invitation.LinkToken!;

        var preview = await fixture.Admission.PreviewAsync(
            "preview-user",
            pin,
            isCode: true);

        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            preview.Status);
        Assert.Equal(matchId, preview.Preview!.MatchId);
        Assert.Null(preview.Preview.YourSeat);
        Assert.Null(preview.Preview.YourReservation);
        Assert.Equal(7, preview.Preview.SelectableSeats.Count);
        var json = JsonSerializer.Serialize(preview.Preview);
        Assert.DoesNotContain("host-user", json, StringComparison.Ordinal);
        Assert.DoesNotContain("preview-user", json, StringComparison.Ordinal);
        Assert.DoesNotContain(pin, json, StringComparison.Ordinal);
        Assert.DoesNotContain(link, json, StringComparison.Ordinal);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            fixture.Rooms.Get(matchId, "preview-user").Status);

        var pinClaim = await fixture.Admission.AdmitAsync(
            "pin-user",
            pin,
            isCode: true,
            1,
            PlayerPosition.East);
        var linkClaim = await fixture.Admission.AdmitAsync(
            "link-user",
            link,
            isCode: false,
            1,
            PlayerPosition.North);
        var repeated = await fixture.Admission.AdmitAsync(
            "pin-user",
            link,
            isCode: false,
            2,
            PlayerPosition.West);

        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            pinClaim.Status);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            linkClaim.Status);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            repeated.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.East),
            repeated.Preview!.YourSeat);
        Assert.Empty(repeated.Preview.SelectableSeats);
        Assert.Equal(
            3,
            fixture.Rooms.Get(matchId, "host-user")
                .Lobby!
                .Seats.Count(seat => seat.IsOccupied));
    }

    [Fact]
    public async Task CompetingClaimsAreAtomicAndOneWinnerKeepsTheSeat()
    {
        var fixture = new Fixture();
        var created = await fixture.CreateAsync("host");

        var claims = await Task.WhenAll(
            fixture.Admission.AdmitAsync(
                "guest-a",
                created.Invitation!.Code,
                isCode: true,
                2,
                PlayerPosition.North),
            fixture.Admission.AdmitAsync(
                "guest-b",
                created.Invitation.Code,
                isCode: true,
                2,
                PlayerPosition.North));

        Assert.Single(
            claims,
            result => result.Status == TeamMatchInvitationAdmissionStatus.Success);
        Assert.Single(
            claims,
            result => result.Status == TeamMatchInvitationAdmissionStatus.Conflict);
        var winner = claims.Single(
            result => result.Status == TeamMatchInvitationAdmissionStatus.Success);
        var winnerUser = winner.Preview == claims[0].Preview ? "guest-a" : "guest-b";
        var repeat = await fixture.Admission.AdmitAsync(
            winnerUser,
            created.Invitation.LinkToken,
            isCode: false,
            1,
            PlayerPosition.West);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.North),
            repeat.Preview!.YourSeat);
    }

    [Fact]
    public async Task NamedReservationRemainsTheOnlySelectableSeatForItsRecipient()
    {
        var fixture = new Fixture();
        var created = await fixture.CreateAsync("host");
        var reserved = fixture.Rooms.Reserve(
            created.Lobby!.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                2,
                PlayerPosition.East,
                "named-user"));
        Assert.Equal(TeamMatchLobbyStatus.Success, reserved.Status);

        var namedPreview = await fixture.Admission.PreviewAsync(
            "named-user",
            created.Invitation!.Code,
            isCode: true);
        Assert.Equal(
            new[] { new TeamMatchSeatAddress(2, PlayerPosition.East) },
            namedPreview.Preview!.SelectableSeats);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.East),
            namedPreview.Preview.YourReservation);

        var outsiderPreview = await fixture.Admission.PreviewAsync(
            "outsider",
            created.Invitation.LinkToken,
            isCode: false);
        Assert.DoesNotContain(
            new TeamMatchSeatAddress(2, PlayerPosition.East),
            outsiderPreview.Preview!.SelectableSeats);

        var outsider = await fixture.Admission.AdmitAsync(
            "outsider",
            created.Invitation.Code,
            isCode: true,
            2,
            PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Conflict,
            outsider.Status);
        var wrongNamedSeat = await fixture.Admission.AdmitAsync(
            "named-user",
            created.Invitation.Code,
            isCode: true,
            1,
            PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Conflict,
            wrongNamedSeat.Status);
        var admitted = await fixture.Admission.AdmitAsync(
            "named-user",
            created.Invitation.LinkToken,
            isCode: false,
            2,
            PlayerPosition.East);
        Assert.Equal(TeamMatchInvitationAdmissionStatus.Success, admitted.Status);
        Assert.Null(admitted.Preview!.YourReservation);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.East),
            admitted.Preview.YourSeat);
    }

    [Fact]
    public async Task InvalidWrongModeClosedExpiredAndForeignGenerationCredentialsAreNotFound()
    {
        var fixture = new Fixture();
        var created = await fixture.CreateAsync("host");
        var wrongMode = await fixture.Registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.Multiplayer,
                "different-room"));
        Assert.All(
            new[]
            {
                (await fixture.Admission.PreviewAsync(
                    "guest",
                    "malformed",
                    isCode: true)).Status,
                (await fixture.Admission.PreviewAsync(
                    "guest",
                    wrongMode.Code,
                    isCode: true)).Status,
                (await fixture.Admission.PreviewAsync(
                    "guest",
                    wrongMode.LinkToken,
                    isCode: false)).Status,
            },
            status => Assert.Equal(
                TeamMatchInvitationAdmissionStatus.NotFound,
                status));

        await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId,
            LobbyInvitationReleaseReason.Revoked);
        var foreign = await fixture.Registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId,
                "foreign-generation",
                new LobbyInvitationLifetimes(
                    TeamMatchLobbyService.WaitingLifetime,
                    null)));
        Assert.True(foreign.IsIssued);
        var foreignAdmission = await fixture.Admission.AdmitAsync(
            "guest",
            foreign.Code,
            isCode: true,
            1,
            PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            foreignAdmission.Status);
    }

    [Fact]
    public async Task ClosedAndExpiredInvitationWindowsRejectPreviewAndAdmission()
    {
        var closed = new Fixture();
        var closedMatch = await closed.CreateAsync("host");
        await closed.Registry.CloseAdmissionAsync(
            LobbyInvitationMode.TeamMatch,
            closedMatch.Lobby!.MatchId);
        var closedPreview = await closed.Admission.PreviewAsync(
            "guest",
            closedMatch.Invitation!.Code,
            isCode: true);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            closedPreview.Status);

        var expired = new Fixture();
        var expiredMatch = await expired.CreateAsync("host");
        expired.Advance(TeamMatchLobbyService.WaitingLifetime);
        var expiredAdmission = await expired.Admission.AdmitAsync(
            "guest",
            expiredMatch.Invitation!.LinkToken,
            isCode: false,
            1,
            PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            expiredAdmission.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            expired.Rooms.Get(
                expiredMatch.Lobby!.MatchId,
                "guest").Status);
    }

    [Fact]
    public async Task DeadlineIsRecheckedAfterWaitingForTeamMatchMonitor()
    {
        var fixture = new Fixture();
        var created = await fixture.CreateAsync("host");
        var roomMonitor = typeof(TeamMatchLobbyService)
            .GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Rooms)!;
        var registryMonitor = typeof(InMemoryLobbyInvitationRegistry)
            .GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Registry)!;
        using var monitorHeld = new ManualResetEventSlim();
        using var releaseMonitor = new ManualResetEventSlim();
        var blocker = Task.Run(() =>
        {
            lock (roomMonitor)
            {
                monitorHeld.Set();
                if (!releaseMonitor.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Team Match monitor was not released.");
                }
            }
        });

        Task<TeamMatchInvitationAdmissionResult>? admission = null;
        try
        {
            Assert.True(monitorHeld.Wait(TimeSpan.FromSeconds(10)));
            admission = Task.Run(() =>
                fixture.Admission.AdmitAsync(
                    "guest",
                    created.Invitation!.Code,
                    isCode: true,
                    1,
                    PlayerPosition.East));
            Assert.True(SpinWait.SpinUntil(
                () =>
                {
                    var entered = Monitor.TryEnter(registryMonitor);
                    if (entered)
                    {
                        Monitor.Exit(registryMonitor);
                    }

                    return !entered;
                },
                TimeSpan.FromSeconds(10)));
            fixture.Advance(TeamMatchLobbyService.WaitingLifetime);
        }
        finally
        {
            releaseMonitor.Set();
        }

        await blocker;
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            (await admission!).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            fixture.Rooms.Get(created.Lobby!.MatchId, "guest").Status);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();

        public Fixture()
        {
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)42, 32).ToArray()),
                    },
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SecureLobbyInvitationRandom());
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4),
                timeProvider: this.clock);
            this.Admission = new TeamMatchCoordinatedAdmissionService(
                this.Registry,
                this.Rooms);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedAdmissionService Admission { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(
            2026,
            12,
            2,
            12,
            0,
            0,
            TimeSpan.Zero).Ticks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref this.ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref this.ticks, duration.Ticks);
    }
}
