namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.WebApi;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class CoordinatedMultiplayerClosureTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryClosurePreservesRunningRoomsAndReleasesWaitingInvitations()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(
            CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        await ExerciseAsync(
            rooms,
            new InMemoryCoordinatedMultiplayerClosure(registry, rooms),
            new InMemoryCoordinatedMultiplayerStart(registry, rooms),
            registry,
            (host, max) => registry.CreateMultiplayerAsync(rooms, host, max),
            (room, user) => registry.RotateMultiplayerAsync(rooms, room, user),
            (user, credential) => registry.RedeemMultiplayerAsync(rooms, user, credential, true),
            clock);
        await QuarantineAsync(clock);
    }

    internal static async Task ExerciseAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerClosure closure,
        ICoordinatedMultiplayerStart start,
        ILobbyInvitationRegistry invitations,
        Func<string, int, Task<PrestartInvitationResult>> create,
        Func<string, string, Task<PrestartInvitationResult>> rotate,
        Func<string, string?, Task<PrestartRoomResult>> redeem,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => closure.ExpireAsync(0, Cancellation));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => closure.ExpireAsync(1001, Cancellation));
        var cancelled = await create("cancel-host", 4);
        var id = cancelled.Room!.RoomId;
        Assert.Equal(PrestartRoomStatus.NotHost, (await closure.CancelAsync(id, "other", Cancellation)).Status);
        Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, id));
        Assert.Equal(PrestartRoomStatus.Success, (await closure.CancelAsync(id, "cancel-host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await closure.CancelAsync(id, "cancel-host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.NotHost, (await closure.CancelAsync(id, "other", Cancellation)).Status);
        Assert.Equal(MultiplayerRoomStatus.Cancelled, (await rooms.FindPrestartAsync(id, Cancellation))!.Status);
        Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, id));
        Assert.Equal(PrestartRoomStatus.NotFound, (await redeem("late", cancelled.Invitation!.Code)).Status);
        Assert.NotEqual(LobbyInvitationResolveStatus.Resolved, (await invitations.ResolveByLinkTokenAsync(cancelled.Invitation.LinkToken)).Status);
        Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await rotate(id, "cancel-host")).Status);

        var first = await create("expire-one", 4);
        var second = await create("expire-two", 4);
        var starting = await create("starting", 4);
        var running = await create("running", 4);
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, starting.Room!.RoomId, "starting");
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, running.Room!.RoomId, "running");
        var startingLease = await start.BeginAsync(starting.Room.RoomId, "starting", Cancellation);
        var runningLease = await start.BeginAsync(running.Room.RoomId, "running", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, startingLease.Status);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(runningLease.Lease!, true, Cancellation)).Status);
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(10));
        Assert.Equal(0, await closure.ExpireAsync(10, Cancellation));
        clock.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(1, await closure.ExpireAsync(1, Cancellation));
        Assert.Equal(1, await closure.ExpireAsync(1, Cancellation));
        Assert.Equal(0, await closure.ExpireAsync(10, Cancellation));
        foreach (var expired in new[] { first, second })
        {
            Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(expired.Room!.RoomId, Cancellation))!.Status);
            Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, expired.Room.RoomId));
            Assert.Equal(PrestartRoomStatus.NotFound, (await redeem("late", expired.Invitation!.Code)).Status);
        }

        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await closure.CancelAsync(starting.Room.RoomId, "starting", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await closure.CancelAsync(running.Room.RoomId, "running", Cancellation)).Status);
        Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, starting.Room.RoomId));
        Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, running.Room.RoomId));
        Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindPrestartAsync(starting.Room.RoomId, Cancellation))!.Status);
        Assert.Equal(MultiplayerRoomStatus.Started, (await rooms.FindPrestartAsync(running.Room.RoomId, Cancellation))!.Status);

        var race = await create("race-host", 4);
        var raceId = race.Room!.RoomId;
        using var go = new ManualResetEventSlim();
        var cancel = Task.Run(async () =>
        {
            go.Wait();
            return await closure.CancelAsync(raceId, "race-host", Cancellation);
        });
        var rotation = Task.Run(async () =>
        {
            go.Wait();
            return await rotate(raceId, "race-host");
        });
        var admission = Task.Run(async () =>
        {
            go.Wait();
            return await redeem("race-guest", race.Invitation!.Code);
        });
        go.Set();
        await Task.WhenAll(cancel, rotation, admission).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(PrestartRoomStatus.Success, (await cancel).Status);
        Assert.Contains((await rotation).Status, new[] { PrestartInvitationStatus.Success, PrestartInvitationStatus.LobbyClosed });
        Assert.Contains((await admission).Status, new[] { PrestartRoomStatus.Success, PrestartRoomStatus.NotFound, PrestartRoomStatus.LobbyClosed });
        Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, raceId));
        Assert.Equal(MultiplayerRoomStatus.Cancelled, (await rooms.FindPrestartAsync(raceId, Cancellation))!.Status);

        var startRace = await create("start-race", 4);
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, startRace.Room!.RoomId, "start-race");
        using var begin = new ManualResetEventSlim();
        var cancelStart = Task.Run(async () =>
        {
            begin.Wait();
            return await closure.CancelAsync(startRace.Room.RoomId, "start-race", Cancellation);
        });
        var startTask = Task.Run(async () =>
        {
            begin.Wait();
            return await start.BeginAsync(startRace.Room.RoomId, "start-race", Cancellation);
        });
        begin.Set();
        await Task.WhenAll(cancelStart, startTask).WaitAsync(TimeSpan.FromSeconds(15));
        var outcome = await startTask;
        if (outcome.Status == PrestartRoomStatus.Success)
        {
            Assert.Equal(PrestartRoomStatus.LobbyClosed, (await cancelStart).Status);
            Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, startRace.Room.RoomId));
        }
        else
        {
            Assert.Equal(PrestartRoomStatus.Success, (await cancelStart).Status);
            Assert.Equal(PrestartRoomStatus.LobbyClosed, outcome.Status);
            Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, startRace.Room.RoomId));
        }

        var expiryRace = await create("expiry-race", 4);
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, expiryRace.Room!.RoomId, "expiry-race");
        clock.Advance(TimeSpan.FromHours(24));
        using var expireGo = new ManualResetEventSlim();
        var expire = Task.Run(async () =>
        {
            expireGo.Wait();
            return await closure.ExpireAsync(1000, Cancellation);
        });
        var expireStart = Task.Run(async () =>
        {
            expireGo.Wait();
            return await start.BeginAsync(expiryRace.Room.RoomId, "expiry-race", Cancellation);
        });
        var expireRotate = Task.Run(async () =>
        {
            expireGo.Wait();
            return await rotate(expiryRace.Room.RoomId, "expiry-race");
        });
        var expireRedeem = Task.Run(async () =>
        {
            expireGo.Wait();
            return await redeem("expiry-guest", expiryRace.Invitation!.Code);
        });
        expireGo.Set();
        await Task.WhenAll(expire, expireStart, expireRotate, expireRedeem).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(await expire >= 1);
        Assert.Contains((await expireStart).Status, new[] { PrestartRoomStatus.InvitationUnavailable, PrestartRoomStatus.LobbyClosed });
        Assert.Contains((await expireRotate).Status, new[] { PrestartInvitationStatus.AdmissionClosed, PrestartInvitationStatus.LobbyClosed });
        Assert.Contains((await expireRedeem).Status, new[] { PrestartRoomStatus.NotFound, PrestartRoomStatus.LobbyClosed });
        Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(expiryRace.Room.RoomId, Cancellation))!.Status);
        Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, expiryRace.Room.RoomId));
    }

    internal static LobbyInvitationSettings Settings() => LobbyInvitationSettings.Create(new LobbyInvitationOptions
    {
        CurrentKeyId = "test",
        Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
        MaxAllocationAttempts = 1,
    });

    private static async Task QuarantineAsync(CoordinatedMultiplayerStartTests.Clock clock)
    {
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(Settings(), clock.Read, new FixedCodeRandom());
        var closure = new InMemoryCoordinatedMultiplayerClosure(registry, rooms);
        var original = await registry.CreateMultiplayerAsync(rooms, "host", 4);
        Assert.Equal(PrestartRoomStatus.Success, (await closure.CancelAsync(original.Room!.RoomId, "host", Cancellation)).Status);
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync(rooms, "next", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        var reused = await registry.CreateMultiplayerAsync(rooms, "next", 4);
        Assert.Equal(original.Invitation!.Code, reused.Invitation!.Code);
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(1, await closure.ExpireAsync(1, Cancellation));
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync(rooms, "last", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(original.Invitation.Code, (await registry.CreateMultiplayerAsync(rooms, "last", 4)).Invitation!.Code);
    }

    internal sealed class FixedCodeRandom(int code = 123456) : ILobbyInvitationRandom
    {
        private int sequence;

        public int NextInt32(int exclusiveMax) => code;

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(buffer, Interlocked.Increment(ref this.sequence));
            BinaryPrimitives.WriteInt32LittleEndian(buffer[4..], code);
        }
    }
}
