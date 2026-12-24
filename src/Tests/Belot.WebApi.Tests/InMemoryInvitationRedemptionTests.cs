namespace Belot.WebApi.Tests;

using System.Reflection;

using Belot.Engine.Players;
using Belot.WebApi;

using Xunit;

public sealed class InMemoryInvitationRedemptionTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameCredentialAdmitsDistinctUsersAndEnforcesDuplicateAndCapacity(bool isCode)
    {
        var fixture = new Fixture();
        var room = await fixture.Rooms.CreatePrestartAsync("host", 4, Cancellation);
        var invitation = await fixture.Registry.IssueAsync(Request(room));
        var credential = isCode ? invitation.Code : invitation.LinkToken;
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(index =>
            Task.Run(() => fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, $"guest-{index}", credential, isCode))));

        Assert.All(results, result => Assert.Equal(PrestartRoomStatus.Success, result.Status));
        Assert.Equal(PrestartRoomStatus.AlreadyMember, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest-0", credential, isCode)).Status);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "extra", credential, isCode)).Status);
        Assert.Equal(4, (await fixture.Rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);
    }

    [Fact]
    public async Task ConcurrentDuplicateAndCapacityAdmissionsAreSerialized()
    {
        var fixture = new Fixture();
        var room = await fixture.Rooms.CreatePrestartAsync("host", 2, Cancellation);
        var invitation = await fixture.Registry.IssueAsync(Request(room));
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", invitation.Code, true))));
        Assert.Single(duplicates, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(duplicates, result => result.Status == PrestartRoomStatus.AlreadyMember);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "extra", invitation.Code, true)).Status);

        var otherRoom = await fixture.Rooms.CreatePrestartAsync("other-host", 2, Cancellation);
        var otherInvitation = await fixture.Registry.IssueAsync(Request(otherRoom));
        var competing = await Task.WhenAll(Enumerable.Range(0, 2).Select(index =>
            Task.Run(() => fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, $"guest-{index}", otherInvitation.LinkToken, false))));
        Assert.Single(competing, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(competing, result => result.Status == PrestartRoomStatus.RoomFull);
        Assert.Equal(2, (await fixture.Rooms.FindPrestartAsync(otherRoom.RoomId, Cancellation))!.Members.Count);
    }

    [Fact]
    public async Task WrongModeAndRotationNeverAdmitWithOldCredentials()
    {
        var fixture = new Fixture();
        var room = await fixture.Rooms.CreatePrestartAsync("host", 4, Cancellation);
        var wrongMode = await fixture.Registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.TeamMatch, room.RoomId));
        var request = Request(room);
        var old = await fixture.Registry.IssueAsync(request);
        var current = await fixture.Registry.RotateAsync(request);

        Assert.True(current.IsIssued);
        foreach (var invitation in new[] { wrongMode, old })
        {
            Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", invitation.Code, true)).Status);
            Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", invitation.LinkToken, false)).Status);
        }

        Assert.Equal(PrestartRoomStatus.Success, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", current.Code, true)).Status);
        Assert.Equal(2, (await fixture.Rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);
    }

    [Fact]
    public async Task ExpiredClosedMissingAndStartingRoomsRefuseAdmission()
    {
        var fixture = new Fixture();
        var expiredRoom = await fixture.Rooms.CreatePrestartAsync("expired-host", 4, Cancellation);
        var expired = await fixture.Registry.IssueAsync(new LobbyInvitationRequest(
            LobbyInvitationMode.Multiplayer,
            expiredRoom.RoomId,
            Lifetimes: new LobbyInvitationLifetimes(TimeSpan.FromMinutes(1), null)));
        fixture.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", expired.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", expired.LinkToken, false)).Status);

        var closedRoom = await fixture.Rooms.CreatePrestartAsync("closed-host", 4, Cancellation);
        var closed = await fixture.Registry.IssueAsync(Request(closedRoom));
        await fixture.Registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, closedRoom.RoomId);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", closed.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", closed.LinkToken, false)).Status);

        var missing = await fixture.Registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, "missing-room"));
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", missing.Code, true)).Status);

        var reservationRoom = await fixture.Rooms.CreatePrestartAsync("reservation-host", 4, Cancellation);
        var reservation = await fixture.Registry.IssueAsync(new LobbyInvitationRequest(
            LobbyInvitationMode.Multiplayer,
            reservationRoom.RoomId,
            Lifetimes: new LobbyInvitationLifetimes(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1))));
        fixture.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", reservation.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", reservation.LinkToken, false)).Status);

        var startingRoom = await fixture.Rooms.CreatePrestartAsync("starting-host", 4, Cancellation);
        var starting = await fixture.Registry.IssueAsync(Request(startingRoom));
        await fixture.Rooms.AdmitVerifiedAsync(startingRoom.RoomId, "existing", Cancellation);
        await fixture.Rooms.SelectSeatAsync(startingRoom.RoomId, "existing", PlayerPosition.East, Cancellation);
        await fixture.Rooms.SetPrestartReadyAsync(startingRoom.RoomId, "starting-host", true, Cancellation);
        await fixture.Rooms.SetPrestartReadyAsync(startingRoom.RoomId, "existing", true, Cancellation);
        await fixture.Rooms.SetBotAsync(startingRoom.RoomId, "starting-host", PlayerPosition.North, "random", Cancellation);
        await fixture.Rooms.SetBotAsync(startingRoom.RoomId, "starting-host", PlayerPosition.West, "random", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, (await fixture.Rooms.BeginPrestartAsync(startingRoom.RoomId, "starting-host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", starting.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", starting.LinkToken, false)).Status);
        Assert.Single((await fixture.Rooms.FindPrestartAsync(expiredRoom.RoomId, Cancellation))!.Members);
        Assert.Single((await fixture.Rooms.FindPrestartAsync(closedRoom.RoomId, Cancellation))!.Members);
        Assert.Single((await fixture.Rooms.FindPrestartAsync(reservationRoom.RoomId, Cancellation))!.Members);
        Assert.Equal(2, (await fixture.Rooms.FindPrestartAsync(startingRoom.RoomId, Cancellation))!.Members.Count);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RedemptionHoldsRegistryLockWhileWaitingForRoomAndRotation(bool expiresWhileWaiting, bool isCode)
    {
        var fixture = new Fixture();
        var room = await fixture.Rooms.CreatePrestartAsync("host", 4, Cancellation);
        var request = new LobbyInvitationRequest(
            LobbyInvitationMode.Multiplayer,
            room.RoomId,
            Lifetimes: new LobbyInvitationLifetimes(TimeSpan.FromMinutes(1), null));
        var invitation = await fixture.Registry.IssueAsync(request);
        var credential = isCode ? invitation.Code : invitation.LinkToken;
        using var roomHeld = new ManualResetEventSlim();
        using var releaseRoom = new ManualResetEventSlim();
        using var resolved = new ManualResetEventSlim();
        using var rotationStarted = new ManualResetEventSlim();
        var roomLock = typeof(InMemoryMultiplayerRoomRepository).GetField("sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Rooms)!;
        var registryLock = typeof(InMemoryLobbyInvitationRegistry).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Registry)!;
        var blocker = Task.Run(() =>
        {
            lock (roomLock)
            {
                roomHeld.Set();
                if (!releaseRoom.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Room lock was not released.");
                }
            }
        });

        Task<PrestartRoomResult>? redeem = null;
        Task<LobbyInvitationIssueResult>? rotate = null;
        try
        {
            Assert.True(roomHeld.Wait(TimeSpan.FromSeconds(10)));
            fixture.OnClockRead = () => resolved.Set();
            redeem = Task.Run(() => fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "guest", credential, isCode));
            Assert.True(resolved.Wait(TimeSpan.FromSeconds(10)));
            var entered = Monitor.TryEnter(registryLock);
            if (entered)
            {
                Monitor.Exit(registryLock);
            }

            Assert.False(entered);
            if (expiresWhileWaiting)
            {
                fixture.Advance(TimeSpan.FromMinutes(1));
            }

            rotate = Task.Run(() =>
            {
                rotationStarted.Set();
                return fixture.Registry.RotateAsync(request);
            });
            Assert.True(rotationStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(rotate.IsCompleted);
        }
        finally
        {
            releaseRoom.Set();
        }

        await blocker;
        Assert.Equal(expiresWhileWaiting ? PrestartRoomStatus.NotFound : PrestartRoomStatus.Success, (await redeem!).Status);
        Assert.Equal(expiresWhileWaiting ? LobbyInvitationIssueStatus.AdmissionClosed : LobbyInvitationIssueStatus.Issued, (await rotate!).Status);
        Assert.Equal(expiresWhileWaiting ? 1 : 2, (await fixture.Rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);
        Assert.Equal(PrestartRoomStatus.NotFound, (await fixture.Registry.RedeemMultiplayerAsync(fixture.Rooms, "late", credential, isCode)).Status);
    }

    private static LobbyInvitationRequest Request(PrestartMultiplayerRoom room) =>
        new(LobbyInvitationMode.Multiplayer, room.RoomId);

    private sealed class Fixture
    {
        private long ticks = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).Ticks;

        public Fixture()
        {
            var settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
            {
                CurrentKeyId = "test",
                Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
            });
            this.Registry = new InMemoryLobbyInvitationRegistry(settings, this.GetNow, new SecureLobbyInvitationRandom());
        }

        public InMemoryMultiplayerRoomRepository Rooms { get; } = new();

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public Action? OnClockRead { get; set; }

        public void Advance(TimeSpan duration) => Interlocked.Add(ref this.ticks, duration.Ticks);

        private DateTimeOffset GetNow()
        {
            var now = new DateTimeOffset(Interlocked.Read(ref this.ticks), TimeSpan.Zero);
            this.OnClockRead?.Invoke();
            return now;
        }
    }
}
