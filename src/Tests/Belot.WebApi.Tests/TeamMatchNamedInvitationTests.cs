namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchNamedInvitationTests
{
    [Fact]
    public async Task RecipientSeesAndAcceptsPrivateExactSeatWithoutOrdinaryCredential()
    {
        var fixture = new Fixture(101, 102);
        var created = await fixture.CreateAsync("host");
        var invited = fixture.Reserve(
            created.Lobby!.MatchId,
            2,
            PlayerPosition.West,
            "invited");

        Assert.Empty(fixture.Rooms.ListInvitations("outsider").Invitations!);
        var list = fixture.Rooms.ListInvitations("invited");
        var invite = Assert.Single(list.Invitations!);
        Assert.Equal(invited.InvitationId, invite.InvitationId);
        Assert.Equal(2, invite.Table);
        Assert.Equal(PlayerPosition.West, invite.Seat);

        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "outsider",
                invite.InvitationId)).Status);
        var accepted = await fixture.Named.AcceptAsync(
            created.Lobby.MatchId,
            "invited",
            invite.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.West),
            accepted.Lobby!.YourSeat);
        Assert.Empty(fixture.Rooms.ListInvitations("invited").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "invited",
                invite.InvitationId)).Status);
    }

    [Fact]
    public async Task RevokedReplacedExpiredAndConsumedNamedInvitationsCannotBeReused()
    {
        var fixture = new Fixture(201, 202, 203);
        var created = await fixture.CreateAsync("host");
        var first = fixture.Reserve(
            created.Lobby!.MatchId,
            1,
            PlayerPosition.East,
            "first");
        fixture.Rooms.Reserve(
            created.Lobby.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                1,
                PlayerPosition.East,
                "second"));
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "first",
                first.InvitationId)).Status);
        var second = Assert.Single(
            fixture.Rooms.ListInvitations("second").Invitations!);
        Assert.NotEqual(first.InvitationId, second.InvitationId);

        fixture.Rooms.Reserve(
            created.Lobby.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                1,
                PlayerPosition.East,
                null));
        Assert.Empty(fixture.Rooms.ListInvitations("second").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "second",
                second.InvitationId)).Status);

        var reserved = fixture.Reserve(
            created.Lobby.MatchId,
            2,
            PlayerPosition.North,
            "ordinary");
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            (await fixture.Admission.AdmitAsync(
                "ordinary",
                created.Invitation!.Code,
                isCode: true,
                2,
                PlayerPosition.North)).Status);
        Assert.Empty(fixture.Rooms.ListInvitations("ordinary").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "ordinary",
                reserved.InvitationId)).Status);

        var late = fixture.Reserve(
            created.Lobby.MatchId,
            2,
            PlayerPosition.West,
            "late");
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Empty(fixture.Rooms.ListInvitations("late").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.NotFound,
            (await fixture.Named.AcceptAsync(
                created.Lobby.MatchId,
                "late",
                late.InvitationId)).Status);
    }

    [Fact]
    public async Task ConcurrentOrdinaryAndNamedAdmissionClaimOnce()
    {
        var fixture = new Fixture(301);
        var created = await fixture.CreateAsync("host");
        var invite = fixture.Reserve(
            created.Lobby!.MatchId,
            1,
            PlayerPosition.North,
            "invited");

        var ordinary = fixture.Admission.AdmitAsync(
            "invited",
            created.Invitation!.Code,
            isCode: true,
            1,
            PlayerPosition.North);
        var named = fixture.Named.AcceptAsync(
            created.Lobby.MatchId,
            "invited",
            invite.InvitationId);
        await Task.WhenAll(ordinary, named);

        Assert.True(
            ordinary.Result.Status
                == TeamMatchInvitationAdmissionStatus.Success
            || named.Result.Status == TeamMatchLobbyStatus.Success);
        Assert.Empty(fixture.Rooms.ListInvitations("invited").Invitations!);
        var lobby = fixture.Rooms.Get(
            created.Lobby.MatchId,
            "invited").Lobby!;
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.North),
            lobby.YourSeat);
        Assert.Single(lobby.Seats.Where(
            seat => seat.IsOccupied && seat.IsYou));
    }

    [Fact]
    public async Task OrdinaryRotationPreservesNamedInvitationDuringActiveAndUnresolvedStates()
    {
        var fixture = new Fixture(401, 402, 403);
        var created = await fixture.CreateAsync("host");
        var invite = fixture.Reserve(
            created.Lobby!.MatchId,
            2,
            PlayerPosition.West,
            "invited");
        var lease = fixture.Rooms.BeginRegistryManagedV2Rotation(
            created.Lobby.MatchId,
            "host").Lease!;
        var candidateId = Guid.NewGuid();
        Assert.True(fixture.Rooms.PublishRegistryManagedV2RotationCandidate(
            lease,
            candidateId));
        Assert.True(fixture.Rooms.MarkRegistryManagedV2RotationUnresolved(
            lease));

        Assert.Single(fixture.Rooms.ListInvitations("invited").Invitations!);
        var accepted = await fixture.Named.AcceptAsync(
            created.Lobby.MatchId,
            "invited",
            invite.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.West),
            accepted.Lobby!.YourSeat);
        fixture.Rooms.RollbackRegistryManagedV2Rotation(lease);
        fixture.Rooms.RelinquishRegistryManagedV2RotationExecution(lease);

        var second = await fixture.CreateAsync("other-host");
        var secondInvite = fixture.Reserve(
            second.Lobby!.MatchId,
            2,
            PlayerPosition.East,
            "second",
            "other-host");
        var rotation = await fixture.Rotation.RotateAsync(
            second.Lobby.MatchId,
            "other-host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotation.Status);
        Assert.Contains(
            secondInvite.InvitationId,
            fixture.Rooms.ListInvitations("second").Invitations!
                .Select(invitation => invitation.InvitationId));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await fixture.Named.AcceptAsync(
                second.Lobby.MatchId,
                "second",
                secondInvite.InvitationId)).Status);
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
                            Enumerable.Repeat((byte)9, 32).ToArray()),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SequenceRandom(codes));
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4),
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
            this.Rotation = new TeamMatchCoordinatedRotationService(
                this.Registry,
                this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedAdmissionService Admission { get; }

        public TeamMatchCoordinatedNamedInvitationService Named { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedRotationService Rotation { get; }

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public TeamMatchReplacementInvitationDto Reserve(
            string matchId,
            int table,
            PlayerPosition seat,
            string userId,
            string host = "host")
        {
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                this.Rooms.Reserve(
                    matchId,
                    host,
                    new ReserveTeamMatchSeatRequest(
                        table,
                        seat,
                        userId)).Status);
            return Assert.Single(
                this.Rooms.ListInvitations(userId).Invitations!
                    .Where(invitation => invitation.MatchId == matchId));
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
            2,
            18,
            0,
            0,
            TimeSpan.Zero).Ticks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref this.ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref this.ticks, duration.Ticks);
    }
}
