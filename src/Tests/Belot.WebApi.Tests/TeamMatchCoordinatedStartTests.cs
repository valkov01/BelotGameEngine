namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Microsoft.Extensions.Configuration;

using Xunit;

public sealed class TeamMatchCoordinatedStartTests
{
    [Fact]
    public async Task HostStartsOneHumanSevenBotsAndClosesOnlyAdmission()
    {
        var fixture = new Fixture(101);
        var created = await fixture.CreateReadyAsync("host");

        var started = await fixture.Start.StartAsync(
            created.Lobby!.MatchId,
            "host");

        Assert.Equal(TeamMatchLobbyStatus.Success, started.Status);
        Assert.True(started.Lobby!.IsStarted);
        Assert.Single(started.Lobby.Seats.Where(
            seat => seat.IsOccupied && seat.IsYou));
        Assert.Equal(7, started.Lobby.Seats.Count(
            seat => seat.BotProfileId is not null));
        var game = fixture.Rooms.GetCoordinatorForAudit(
            created.Lobby.MatchId);
        Assert.NotNull(game);
        var active = await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId);
        Assert.NotNull(active);
        Assert.NotNull(active!.AdmissionClosedAt);
        Assert.Null(active.ReservationExpiresAt);
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await fixture.Registry.ResolveByCodeAsync(
                created.Invitation!.Code)).Status);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            (await fixture.Admission.AdmitAsync(
                "late",
                created.Invitation.LinkToken,
                isCode: false,
                2,
                PlayerPosition.West)).Status);

        var invited = fixture.Rooms.InviteRegistryManagedLiveReplacement(
            created.Lobby.MatchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                2,
                PlayerPosition.South,
                "live-replacement"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invited.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "live-replacement",
                invited.Invitation!.InvitationId)).Status);
    }

    [Fact]
    public async Task UnauthorizedIncompleteExpiredAndCapacityLimitedStartsAreRejected()
    {
        var unauthorized = new Fixture(201);
        var ready = await unauthorized.CreateReadyAsync("host");
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await unauthorized.Start.StartAsync(
                ready.Lobby!.MatchId,
                "other")).Status);

        var incomplete = new Fixture(202);
        var waiting = await incomplete.CreateAsync("host");
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await incomplete.Start.StartAsync(
                waiting.Lobby!.MatchId,
                "host")).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            incomplete.Rooms.GetLifecycleStateForAudit(
                waiting.Lobby.MatchId));

        var expired = new Fixture(203);
        var expiredReady = await expired.CreateReadyAsync("host");
        expired.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await expired.Start.StartAsync(
                expiredReady.Lobby!.MatchId,
                "host")).Status);

        var closed = new Fixture(206);
        var closedReady = await closed.CreateReadyAsync("host");
        await closed.Registry.CloseAdmissionAsync(
            LobbyInvitationMode.TeamMatch,
            closedReady.Lobby!.MatchId);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await closed.Start.StartAsync(
                closedReady.Lobby.MatchId,
                "host")).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            closed.Rooms.GetLifecycleStateForAudit(
                closedReady.Lobby.MatchId));
        var movableFixture = new Fixture(207);
        var movable = await movableFixture.CreateAsync("movable-host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            movableFixture.Rooms.Move(
                movable.Lobby!.MatchId,
                "movable-host",
                new MoveTeamMatchSeatRequest(
                    1,
                    PlayerPosition.North)).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            movableFixture.Rooms.CancelForLifecycle(
                movable.Lobby.MatchId,
                "movable-host").Status);

        var capacity = new Fixture(204, 205, 1);
        var first = await capacity.CreateReadyAsync("first-host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await capacity.Start.StartAsync(
                first.Lobby!.MatchId,
                "first-host")).Status);
        var second = await capacity.CreateReadyAsync("second-host");
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await capacity.Start.StartAsync(
                second.Lobby!.MatchId,
                "second-host")).Status);
    }

    [Fact]
    public async Task ConstructionFailureRollsBackAndConcurrentStartPublishesOneGame()
    {
        var fail = new Fixture(
            301,
            createGame: (_, _) =>
                throw new InvalidOperationException(
                    "private construction detail"));
        var created = await fail.CreateReadyAsync("host");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fail.Start.StartAsync(
                created.Lobby!.MatchId,
                "host"));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            fail.Rooms.GetLifecycleStateForAudit(
                created.Lobby.MatchId));
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fail.Registry.ResolveByCodeAsync(
                created.Invitation!.Code)).Status);

        var fixture = new Fixture(302);
        var ready = await fixture.CreateReadyAsync("host");
        var starts = await Task.WhenAll(
            fixture.Start.StartAsync(
                ready.Lobby!.MatchId,
                "host"),
            fixture.Start.StartAsync(
                ready.Lobby.MatchId,
                "host"));
        Assert.Single(
            starts,
            result => result.Status == TeamMatchLobbyStatus.Success);
        Assert.Single(
            starts,
            result => result.Status == TeamMatchLobbyStatus.Conflict);
        Assert.NotNull(fixture.Rooms.GetCoordinatorForAudit(
            ready.Lobby.MatchId));

        var rotationRace = new Fixture(303, 304);
        var raceReady = await rotationRace.CreateReadyAsync("race-host");
        var rotate = rotationRace.RotateAsync(
            raceReady.Lobby!.MatchId,
            "race-host");
        var start = rotationRace.Start.StartAsync(
            raceReady.Lobby.MatchId,
            "race-host");
        var admit = rotationRace.Admission.AdmitAsync(
            "racer",
            raceReady.Invitation!.Code,
            isCode: true,
            2,
            PlayerPosition.West);
        var rotationResult = await rotate;
        var startResult = await start;
        var admissionResult = await admit;
        Assert.NotNull(rotationRace.Rooms.GetCoordinatorForAudit(
            raceReady.Lobby.MatchId));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            startResult.Status);
        Assert.True(
            rotationResult.Status
                == TeamMatchInvitationRotationStatus.Success
            || rotationResult.Status
                == TeamMatchInvitationRotationStatus.Conflict);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            admissionResult.Status);
    }

    [Fact]
    public async Task RecoveryRetainsCandidateAcrossUnexpectedAndMissingInvitation()
    {
        var fixture = new Fixture(305, 306);
        var created = await fixture.CreateReadyAsync("host");
        var lease = fixture.Rooms.BeginStart(
            created.Lobby!.MatchId,
            "host").Lease!;
        var candidate = fixture.Rooms.ConstructStart(lease);
        Assert.NotNull(candidate);
        Assert.True(fixture.Rooms.MarkStartUnresolved(lease));
        var initial = fixture.Rooms.GetStartRecoveryStateForAudit(
            created.Lobby.MatchId)!;
        Assert.Null(initial.ExecutionId);
        Assert.Same(candidate!.Game, initial.PendingGame);

        Assert.True(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId,
            LobbyInvitationReleaseReason.Revoked));
        var result = await fixture.Start.StartAsync(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(TeamMatchLobbyStatus.Conflict, result.Status);
        var afterMissing = fixture.Rooms.GetStartRecoveryStateForAudit(
            created.Lobby.MatchId)!;
        Assert.Equal(initial.AttemptId, afterMissing.AttemptId);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Starting,
            afterMissing.LifecycleState);
        Assert.True(afterMissing.Unresolved);
        Assert.Null(afterMissing.ExecutionId);
        Assert.Same(candidate.Game, afterMissing.PendingGame);

        var foreign = await fixture.Registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId,
                "foreign-generation"));
        Assert.True(foreign.IsIssued);
        var unexpected = await fixture.Start.StartAsync(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            unexpected.Status);
        var afterUnexpected = fixture.Rooms.GetStartRecoveryStateForAudit(
            created.Lobby.MatchId)!;
        Assert.Equal(initial.AttemptId, afterUnexpected.AttemptId);
        Assert.Same(candidate.Game, afterUnexpected.PendingGame);
        Assert.Null(afterUnexpected.ExecutionId);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();

        public Fixture(
            int code,
            Func<int, bool, TeamMatchCoreCoordinator>? createGame = null,
            int maximumActiveMatches = 20)
            : this(
                new[] { code },
                createGame,
                maximumActiveMatches)
        {
        }

        public Fixture(
            int firstCode,
            int secondCode,
            int maximumActiveMatches)
            : this(
                new[] { firstCode, secondCode },
                null,
                maximumActiveMatches)
        {
        }

        public Fixture(int firstCode, int secondCode)
            : this(firstCode, secondCode, 20)
        {
        }

        private Fixture(
            IEnumerable<int> codes,
            Func<int, bool, TeamMatchCoreCoordinator>? createGame,
            int maximumActiveMatches)
        {
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)13, 32).ToArray()),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SequenceRandom(codes));
            var configuration =
                new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["TeamMatch:Automation:MaximumActiveMatches"] =
                                maximumActiveMatches.ToString(),
                        })
                    .Build();
            this.Rooms = new TeamMatchLobbyService(
                configuration,
                createGame ?? ((_, _) =>
                    new TeamMatchCoreCoordinator(4, 17)),
                timeProvider: this.clock);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
            this.Admission = new TeamMatchCoordinatedAdmissionService(
                this.Registry,
                this.Rooms);
            this.Named = new TeamMatchCoordinatedNamedInvitationService(
                this.Registry,
                this.Rooms);
            this.Start = new TeamMatchCoordinatedStartService(
                this.Registry,
                this.Rooms);
            this.Rotation = new TeamMatchCoordinatedRotationService(
                this.Registry,
                this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedAdmissionService Admission { get; }

        public TeamMatchCoordinatedNamedInvitationService Named { get; }

        public TeamMatchCoordinatedStartService Start { get; }

        public TeamMatchCoordinatedRotationService Rotation { get; }

        public Task<TeamMatchInvitationRotationResult> RotateAsync(
            string matchId,
            string host) =>
            this.Rotation.RotateAsync(matchId, host);

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public async Task<TeamMatchCreationResult> CreateReadyAsync(
            string host)
        {
            var created = await this.CreateAsync(host);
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

                    Assert.Equal(
                        TeamMatchLobbyStatus.Success,
                        this.Rooms.SetBot(
                            created.Lobby!.MatchId,
                            host,
                            new SetTeamMatchBotRequest(
                                table,
                                seat,
                                "random")).Status);
                }
            }

            return created;
        }

        public void Advance(TimeSpan duration) =>
            this.clock.Advance(duration);
    }

    private sealed class SequenceRandom(IEnumerable<int> codes)
        : ILobbyInvitationRandom
    {
        private readonly Queue<int> codes = new(codes);
        private int fill;

        public int NextInt32(int exclusiveMax)
        {
            var code = this.codes.Dequeue();
            Assert.InRange(code, 0, exclusiveMax - 1);
            return code;
        }

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(
                buffer,
                Interlocked.Increment(ref this.fill));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(
            2026,
            12,
            4,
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
