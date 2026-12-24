namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchTerminalLifecycleTests
{
    [Fact]
    public async Task CancellationExpiresAtDeadlineAndReleasesOnlyOwnedReservation()
    {
        var fixture = new Fixture(101, 102, 103);
        var waiting = await fixture.CreateAsync("host");
        fixture.Rooms.Reserve(
            waiting.Lobby!.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                1,
                PlayerPosition.East,
                "named"));
        Assert.Single(fixture.Rooms.ListInvitations("named").Invitations!);

        Assert.Equal(
            TeamMatchTerminalStatus.Forbidden,
            (await fixture.Terminal.CancelAsync(
                waiting.Lobby.MatchId,
                "other")).Status);
        var cancelled = await fixture.Terminal.CancelAsync(
            waiting.Lobby.MatchId,
            "host");
        Assert.Equal(TeamMatchTerminalStatus.Success, cancelled.Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Cancelled,
            fixture.Rooms.GetLifecycleStateForAudit(
                waiting.Lobby.MatchId));
        Assert.Empty(fixture.Rooms.ListInvitations("named").Invitations!);
        Assert.Null(await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            waiting.Lobby.MatchId));
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByCodeAsync(
                waiting.Invitation!.Code)).Status);

        var expired = await fixture.CreateAsync("expired-host");
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);
        var terminal = await fixture.Terminal.ExpireAsync(
            expired.Lobby!.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, terminal.Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            fixture.Rooms.GetLifecycleStateForAudit(
                expired.Lobby.MatchId));
    }

    [Fact]
    public async Task StartedMatchIgnoresWaitingDeadlineAndCompletionKeepsResults()
    {
        var fixture = new Fixture(201);
        var ready = await fixture.CreateReadyAsync("host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await fixture.Start.StartAsync(
                ready.Lobby!.MatchId,
                "host")).Status);
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
            TeamMatchTerminalStatus.Conflict,
            (await fixture.Terminal.ExpireAsync(
                ready.Lobby.MatchId)).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Started,
            fixture.Rooms.GetLifecycleStateForAudit(
                ready.Lobby.MatchId));

        fixture.FinishMatch(ready.Lobby.MatchId, "host");
        var completed = await fixture.Terminal.CompleteAsync(
            ready.Lobby.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, completed.Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Completed,
            fixture.Rooms.GetLifecycleStateForAudit(
                ready.Lobby.MatchId));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            fixture.Rooms.GetMemberResults(
                ready.Lobby.MatchId,
                "host").Status);
        Assert.Null(await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            ready.Lobby.MatchId));
    }

    [Fact]
    public async Task QuarantineBlocksCodeReuseThenAllowsIt()
    {
        var fixture = new Fixture(301, 301, 301);
        var cancelled = await fixture.CreateAsync("host");
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            (await fixture.Terminal.CancelAsync(
                cancelled.Lobby!.MatchId,
                "host")).Status);
        var quarantined = await fixture.CreateAsync("quarantined");
        Assert.Equal(
            TeamMatchCreationStatus.AllocationFailed,
            quarantined.Status);
        fixture.Advance(TimeSpan.FromMinutes(10));
        var reused = await fixture.CreateAsync("reused");
        Assert.Equal(
            TeamMatchCreationStatus.Success,
            reused.Status);
        Assert.Equal(
            cancelled.Invitation!.Code,
            reused.Invitation!.Code);
    }

    [Fact]
    public async Task CancellationSerializesWithAdmissionRotationAndStart()
    {
        var fixture = new Fixture(401, 402);
        var waiting = await fixture.CreateReadyAsync("host");
        var cancel = fixture.Terminal.CancelAsync(
            waiting.Lobby!.MatchId,
            "host");
        var admit = new TeamMatchCoordinatedAdmissionService(
            fixture.Registry,
            fixture.Rooms).AdmitAsync(
                "guest",
                waiting.Invitation!.Code,
                isCode: true,
                2,
                PlayerPosition.West);
        var rotate = new TeamMatchCoordinatedRotationService(
            fixture.Registry,
            fixture.Rooms).RotateAsync(
                waiting.Lobby.MatchId,
                "host");
        var start = fixture.Start.StartAsync(
            waiting.Lobby.MatchId,
            "host");

        await Task.WhenAll(cancel, admit, rotate, start);
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            cancel.Result.Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Cancelled,
            fixture.Rooms.GetLifecycleStateForAudit(
                waiting.Lobby.MatchId));
        Assert.Null(fixture.Rooms.GetCoordinatorForAudit(
            waiting.Lobby.MatchId));
        Assert.Null(await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            waiting.Lobby.MatchId));
    }

    [Fact]
    public async Task UnauthorizedTerminalCancellationRemainsForbiddenAfterState()
    {
        var fixture = new Fixture(501);
        var waiting = await fixture.CreateAsync("host");
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            (await fixture.Terminal.CancelAsync(
                waiting.Lobby!.MatchId,
                "host")).Status);
        Assert.Equal(
            TeamMatchTerminalStatus.Forbidden,
            (await fixture.Terminal.CancelAsync(
                waiting.Lobby.MatchId,
                "other")).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            fixture.Rooms.CancelForLifecycle(
                waiting.Lobby.MatchId,
                "host").Status);
    }

    [Fact]
    public async Task ActualDuplicateReleasePreservesOriginalTimestampAndRejectsReasonMismatch()
    {
        var fixture = new Fixture(601);
        var created = await fixture.CreateAsync("host");
        var transitioned = fixture.Rooms.BeginTerminalTransition(
            created.Lobby!.MatchId,
            "host",
            TeamMatchLobbyLifecycleState.Cancelled);
        Assert.Equal(TeamMatchTerminalStatus.Success, transitioned.Status);
        var released = await fixture.Registry.ReleaseTeamMatchTerminalAsync(
            fixture.Rooms,
            transitioned);
        Assert.Equal(TeamMatchTerminalStatus.Success, released.Status);
        var record = await fixture.Registry.FindInvitationByIdForAuditAsync(
            transitioned.Release!.InvitationId);
        var originalReleasedAt = record!.ReleasedAt;

        var duplicate = transitioned with
        {
            Status = TeamMatchTerminalStatus.Success,
        };
        fixture.Rooms.RestoreTerminalReleaseForAudit(
            transitioned.Release);
        var repeated = await fixture.Registry.ReleaseTeamMatchTerminalAsync(
            fixture.Rooms,
            duplicate);
        Assert.Equal(TeamMatchTerminalStatus.Success, repeated.Status);
        var after = await fixture.Registry.FindInvitationByIdForAuditAsync(
            transitioned.Release.InvitationId);
        Assert.Equal(originalReleasedAt, after!.ReleasedAt);

        fixture.Rooms.RestoreTerminalReleaseForAudit(
            transitioned.Release with
            {
                Reason = LobbyInvitationReleaseReason.Expired,
            });
        var mismatch = await fixture.Registry.ReleaseTeamMatchTerminalAsync(
            fixture.Rooms,
            duplicate with
            {
                Release = transitioned.Release with
                {
                    Reason = LobbyInvitationReleaseReason.Expired,
                },
            });
        Assert.Equal(TeamMatchTerminalStatus.Conflict, mismatch.Status);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();

        public Fixture(params int[] codes)
        {
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)17, 32).ToArray()),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SequenceRandom(codes));
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4, 19),
                timeProvider: this.clock);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
            this.Start = new TeamMatchCoordinatedStartService(
                this.Registry,
                this.Rooms);
            this.Terminal = new TeamMatchCoordinatedLifecycleService(
                this.Registry,
                this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedStartService Start { get; }

        public TeamMatchCoordinatedLifecycleService Terminal { get; }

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
                    if (table == 1
                        && seat == PlayerPosition.South)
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

        public void FinishMatch(string matchId, string host)
        {
            for (var step = 0; step < 20000; step++)
            {
                var game = this.Rooms.GetCoordinatorForAudit(matchId);
                if (game?.IsFinished == true)
                {
                    return;
                }

                var bot = this.Rooms.TryAcquireBotDecision();
                if (bot is not null)
                {
                    Assert.Equal(
                        TeamMatchBotCommitResult.Accepted,
                        this.Rooms.TryCommitBotDecision(
                            bot,
                            bot.Player.Decide(bot.View)));
                    continue;
                }

                var snapshot =
                    this.Rooms.GetPrivateGame(matchId, host).Game!;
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
                    _ => throw new InvalidOperationException(),
                };
                Assert.Equal(
                    TeamMatchLobbyStatus.Success,
                    this.Rooms.SubmitHumanAction(
                        matchId,
                        host,
                        new TeamMatchHumanActionRequest(
                            snapshot.Revision,
                            Guid.NewGuid().ToString("N"),
                            action)).Status);
            }

            Assert.Fail("The match did not finish.");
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
            var value = this.codes.Dequeue();
            Assert.InRange(value, 0, exclusiveMax - 1);
            return value;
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
            5,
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
