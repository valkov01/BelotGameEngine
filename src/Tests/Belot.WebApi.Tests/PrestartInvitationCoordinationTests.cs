namespace Belot.WebApi.Tests;

using System.Buffers.Binary;
using System.Reflection;

using Belot.Engine.Players;
using Belot.WebApi;

using Xunit;

public sealed class PrestartInvitationCoordinationTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task CreationRotationAndFixedDeadlinesPreserveMembersAndQuarantine()
    {
        var fixture = new Fixture(10, 11, 10, 10);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        Assert.Equal(PrestartInvitationStatus.Success, created.Status);
        var room = created.Room!;
        var original = created.Invitation!;
        Assert.Equal(fixture.Now, room.CreatedAt);
        Assert.Equal(room.CreatedAt.AddHours(24), original.Invitation!.AdmissionExpiresAt);
        Assert.Null(original.Invitation.ReservationExpiresAt);
        Assert.Equal(PrestartRoomStatus.Success, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", original.Code, true)).Status);
        Assert.Equal(PrestartInvitationStatus.NotHost, (await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, room.RoomId, "guest")).Status);

        fixture.Advance(TimeSpan.FromHours(23));
        var rotated = await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, room.RoomId, "host");
        Assert.Equal(PrestartInvitationStatus.Success, rotated.Status);
        Assert.Equal(original.Invitation.AdmissionExpiresAt, rotated.Invitation!.Invitation!.AdmissionExpiresAt);
        Assert.Null(rotated.Invitation.Invitation.ReservationExpiresAt);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "late", original.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "late", original.LinkToken, false)).Status);
        Assert.Equal(2, (await fixture.Rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);

        fixture.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        var quarantined = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "other-host", 4);
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, quarantined.Status);
        fixture.Advance(TimeSpan.FromTicks(10));
        var reused = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "other-host", 4);
        Assert.Equal(PrestartInvitationStatus.Success, reused.Status);
        Assert.Equal(original.Code, reused.Invitation!.Code);

        fixture.Advance(TimeSpan.FromMinutes(50));
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, (await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, room.RoomId, "host")).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "late", rotated.Invitation.Code, true)).Status);
        Assert.NotNull(await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, room.RoomId));
    }

    [Fact]
    public async Task AllocationFailureAndExceptionDoNotPublishRoomAndFailedRotationKeepsCredentials()
    {
        var fixture = new Fixture(1, 1, 1);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        Assert.Equal(PrestartInvitationStatus.Success, created.Status);
        var failed = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "other", 4);
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, failed.Status);
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, failed.Invitation!.Status);
        Assert.Equal(1, fixture.RoomCount);
        var rotation = await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, created.Room!.RoomId, "host");
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, rotation.Status);
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await fixture.Registry.ResolveByCodeAsync(created.Invitation!.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", created.Invitation!.LinkToken, false)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "exception", 4));
        Assert.Equal(1, fixture.RoomCount);
    }

    [Fact]
    public async Task ClosedInvitationAndStartingRoomCannotRotate()
    {
        var fixture = new Fixture(1, 2);
        var closed = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "closed", 4);
        await fixture.Registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, closed.Room!.RoomId);
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, (await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, closed.Room.RoomId, "closed")).Status);

        var starting = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        await PrepareStartAsync(fixture.Rooms, starting.Room!.RoomId);
        Assert.Equal(PrestartRoomStatus.Success, (await fixture.Rooms.BeginPrestartAsync(starting.Room.RoomId, "host", Cancellation)).Status);
        Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, starting.Room.RoomId, "host")).Status);
    }

    [Fact]
    public async Task RotationAndRedemptionSerializeWithoutLosingMembers()
    {
        var fixture = new Fixture(1, 2);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        using var start = new ManualResetEventSlim();
        var redeem = Task.Run(async () =>
        {
            start.Wait();
            return await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", created.Invitation!.Code, true);
        });
        var rotate = Task.Run(async () =>
        {
            start.Wait();
            return await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, created.Room!.RoomId, "host");
        });
        start.Set();
        await Task.WhenAll(redeem, rotate).WaitAsync(TimeSpan.FromSeconds(10));
        var rotation = await rotate;
        var redemption = await redeem;
        Assert.Equal(PrestartInvitationStatus.Success, rotation.Status);
        Assert.Contains(redemption.Status, new[] { PrestartRoomStatus.Success, PrestartRoomStatus.NotFound });
        var room = (await fixture.Rooms.FindPrestartAsync(created.Room!.RoomId, Cancellation))!;
        Assert.Equal(redemption.Status == PrestartRoomStatus.Success ? 2 : 1, room.Members.Count);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "late", created.Invitation!.Code, true)).Status);
    }

    [Fact]
    public async Task ExpirationDuringRotationAllocationPreservesOriginalInvitation()
    {
        var fixture = new Fixture(1, 2);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        fixture.Random.OnNext = () => fixture.Advance(TimeSpan.FromHours(24));
        var rotation = await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, created.Room!.RoomId, "host");
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, rotation.Status);
        Assert.Equal(created.Invitation!.Invitation, await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, created.Room.RoomId));
        Assert.Equal(LobbyInvitationResolveStatus.AdmissionClosed, (await fixture.Registry.ResolveByCodeAsync(created.Invitation.Code)).Status);
    }

    [Fact]
    public async Task DelayedRotationStartsQuarantineAtReleaseNotAllocationStart()
    {
        var fixture = new Fixture(1, 2, 1, 1);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        fixture.Random.OnNext = () => fixture.Advance(TimeSpan.FromMinutes(11));
        var rotated = await fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, created.Room!.RoomId, "host");
        fixture.Random.OnNext = null;
        Assert.Equal(created.Invitation!.Invitation!.AdmissionExpiresAt, rotated.Invitation!.Invitation!.AdmissionExpiresAt);
        fixture.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "other", 4)).Status);
        fixture.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.Success, (await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "other", 4)).Status);
    }

    [Fact]
    public async Task RotationWaitingForStartObservesStartingUnderRoomLock()
    {
        var fixture = new Fixture(1, 2);
        var created = await fixture.Registry.CreateMultiplayerAsync(fixture.Rooms, "host", 4);
        var roomId = created.Room!.RoomId;
        await PrepareStartAsync(fixture.Rooms, roomId);
        var roomLock = typeof(InMemoryMultiplayerRoomRepository).GetField("sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Rooms)!;
        var gate = typeof(InMemoryLobbyInvitationRegistry).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Registry)!;
        using var held = new ManualResetEventSlim();
        using var begin = new ManualResetEventSlim();
        var blocker = Task.Run(async () =>
        {
            ValueTask<PrestartRoomResult> result;
            lock (roomLock)
            {
                held.Set();
                if (!begin.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException();
                }

                result = fixture.Rooms.BeginPrestartAsync(roomId, "host", Cancellation);
            }

            return await result;
        });
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        var rotation = Task.Run(() => fixture.Registry.RotateMultiplayerAsync(fixture.Rooms, roomId, "host"));
        try
        {
            Assert.True(SpinWait.SpinUntil(
                () =>
                {
                    if (!Monitor.TryEnter(gate))
                    {
                        return true;
                    }

                    Monitor.Exit(gate);
                    return false;
                },
                TimeSpan.FromSeconds(10)));
        }
        finally
        {
            begin.Set();
        }

        Assert.Equal(PrestartRoomStatus.Success, (await blocker.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await rotation.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(created.Invitation!.Invitation, await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
    }

    private static async Task PrepareStartAsync(InMemoryMultiplayerRoomRepository rooms, string roomId)
    {
        await rooms.AdmitVerifiedAsync(roomId, "guest", Cancellation);
        await rooms.SelectSeatAsync(roomId, "guest", PlayerPosition.East, Cancellation);
        await rooms.SetPrestartReadyAsync(roomId, "host", true, Cancellation);
        await rooms.SetPrestartReadyAsync(roomId, "guest", true, Cancellation);
        await rooms.SetBotAsync(roomId, "host", PlayerPosition.North, "random", Cancellation);
        await rooms.SetBotAsync(roomId, "host", PlayerPosition.West, "random", Cancellation);
    }

    private sealed class Fixture
    {
        private readonly CoordinatedMultiplayerStartTests.Clock clock = new();

        public Fixture(params int[] codes)
        {
            var settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
            {
                CurrentKeyId = "test",
                Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
                MaxAllocationAttempts = 1,
                CodeReuseQuarantine = TimeSpan.FromHours(2),
            });
            this.Rooms = new InMemoryMultiplayerRoomRepository(this.clock);
            this.Random = new SequenceRandom(codes);
            this.Registry = new InMemoryLobbyInvitationRegistry(settings, () => this.Now, this.Random);
        }

        public DateTimeOffset Now => this.clock.GetUtcNow();

        public InMemoryMultiplayerRoomRepository Rooms { get; }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public SequenceRandom Random { get; }

        public int RoomCount => ((System.Collections.IDictionary)typeof(InMemoryMultiplayerRoomRepository)
            .GetField("prestartRooms", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this.Rooms)!).Count;

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);
    }

    private sealed class SequenceRandom(IEnumerable<int> codes) : ILobbyInvitationRandom
    {
        private readonly Queue<int> codes = new(codes);
        private int sequence;

        public Action? OnNext { get; set; }

        public int NextInt32(int exclusiveMax)
        {
            this.OnNext?.Invoke();
            return this.codes.Dequeue();
        }

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(buffer, ++this.sequence);
        }
    }
}
