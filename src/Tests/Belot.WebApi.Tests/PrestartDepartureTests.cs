namespace Belot.WebApi.Tests;

using Belot.Engine.Players;
using Belot.WebApi;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class PrestartDepartureTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryDeparture()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var invitations = new InMemoryLobbyInvitationRegistry(CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        await ExerciseAsync(
            rooms,
            rooms,
            invitations,
            new InMemoryCoordinatedMultiplayerStart(invitations, rooms),
            new InMemoryCoordinatedMultiplayerClosure(invitations, rooms),
            (host, max) => invitations.CreateMultiplayerAsync(rooms, host, max),
            (user, credential) => invitations.RedeemMultiplayerAsync(rooms, user, credential, true),
            clock);
    }

    internal static async Task ExerciseAsync(
        IMultiplayerPrestartRepository rooms,
        IMultiplayerPrestartRepository other,
        ILobbyInvitationRegistry invitations,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerClosure closure,
        Func<string, int, Task<PrestartInvitationResult>> create,
        Func<string, string?, Task<PrestartRoomResult>> redeem,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        var created = await create("departure-host", 3);
        var roomId = created.Room!.RoomId;
        var invitation = created.Invitation!;
        Assert.Equal(PrestartRoomStatus.Success, (await redeem("ready", invitation.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await redeem("unseated", invitation.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, "ready", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, "ready", true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, "departure-host", true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, "departure-host", PlayerPosition.East, "random", Cancellation)).Status);
        var before = (await rooms.FindPrestartAsync(roomId, Cancellation))!;

        Assert.Equal(PrestartRoomStatus.HostCannotLeave, (await rooms.LeaveAsync(roomId, "departure-host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.NotMember, (await rooms.LeaveAsync(roomId, "outsider", Cancellation)).Status);
        await Assert.ThrowsAsync<ArgumentException>(async () => await rooms.LeaveAsync(roomId, " ", Cancellation));
        Assert.Equal(PrestartRoomStatus.NotFound, (await rooms.LeaveAsync("missing-room", "ready", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await redeem("new", invitation.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await other.LeaveAsync(roomId, "unseated", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.NotMember, (await rooms.LeaveAsync(roomId, "unseated", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await redeem("new", invitation.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, "new", PlayerPosition.West, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, "new", true, Cancellation)).Status);
        var otherMember = (await rooms.FindPrestartAsync(roomId, Cancellation))!.Members.Single(m => m.UserId == "new");
        Assert.Equal(PrestartRoomStatus.Success, (await other.LeaveAsync(roomId, "ready", Cancellation)).Status);
        var after = (await other.FindPrestartAsync(roomId, Cancellation))!;
        Assert.Equal(before.Members.Single(m => m.UserId == "departure-host"), after.Members.Single(m => m.UserId == "departure-host"));
        Assert.Equal(otherMember, after.Members.Single(m => m.UserId == "new"));
        Assert.Equal(before.Bots, after.Bots);
        Assert.DoesNotContain(after.Members, m => m.UserId == "ready");
        Assert.DoesNotContain(after.Bots, b => b.Key == PlayerPosition.North);
        Assert.Equal(invitation.Invitation, await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
        Assert.Equal(PrestartRoomStatus.Success, (await redeem("ready", invitation.Code)).Status);
        var rejoined = (await rooms.FindPrestartAsync(roomId, Cancellation))!.Members.Single(m => m.UserId == "ready");
        Assert.Null(rejoined.Seat);
        Assert.False(rejoined.IsReady);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, "ready", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.LeaveAsync(roomId, "ready", Cancellation)).Status);

        var duplicate = await rooms.CreatePrestartAsync("duplicate-departure", 4, Cancellation);
        await rooms.AdmitVerifiedAsync(duplicate.RoomId, "guest", Cancellation);
        var departures = await Task.WhenAll(
            Task.Run(async () => await rooms.LeaveAsync(duplicate.RoomId, "guest", Cancellation)),
            Task.Run(async () => await other.LeaveAsync(duplicate.RoomId, "guest", Cancellation)));
        Assert.Single(departures, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(departures, result => result.Status == PrestartRoomStatus.NotMember);

        var closed = await create("started-host", 4);
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, closed.Room!.RoomId, "started-host");
        var lease = await start.BeginAsync(closed.Room.RoomId, "started-host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, lease.Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.LeaveAsync(closed.Room.RoomId, "guest", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(lease.Lease!, true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.LeaveAsync(closed.Room.RoomId, "guest", Cancellation)).Status);
        Assert.Contains((await rooms.FindPrestartAsync(closed.Room.RoomId, Cancellation))!.Members, m => m.UserId == "guest");

        for (var i = 0; i < 8; i++)
        {
            var racing = await create($"start-race-{i}", 4);
            var id = racing.Room!.RoomId;
            await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, id, racing.Room.HostUserId);
            using var gate = new ManualResetEventSlim();
            var leaving = Task.Run(async () =>
            {
                gate.Wait();
                return await rooms.LeaveAsync(id, "guest", Cancellation);
            });
            var starting = Task.Run(async () =>
            {
                gate.Wait();
                return await start.BeginAsync(id, racing.Room.HostUserId, Cancellation);
            });
            gate.Set();
            await Task.WhenAll(leaving, starting).WaitAsync(TimeSpan.FromSeconds(10));
            var current = (await rooms.FindPrestartAsync(id, Cancellation))!;
            if (leaving.Result.Status == PrestartRoomStatus.Success)
            {
                Assert.Equal(PrestartRoomStatus.NotEnoughPlayers, starting.Result.Status);
                Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, current.Status);
                Assert.Single(current.Members);
            }
            else
            {
                Assert.Equal(PrestartRoomStatus.LobbyClosed, leaving.Result.Status);
                Assert.Equal(PrestartRoomStatus.Success, starting.Result.Status);
                Assert.Contains(current.Members, m => m.UserId == "guest");
                Assert.Equal(PrestartRoomStatus.LobbyClosed, (await other.LeaveAsync(id, "guest", Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(starting.Result.Lease!, true, Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.LobbyClosed, (await other.LeaveAsync(id, "guest", Cancellation)).Status);
            }
        }

        for (var i = 0; i < 8; i++)
        {
            var racing = await rooms.CreatePrestartAsync($"seat-race-{i}", 4, Cancellation);
            var id = racing.RoomId;
            await rooms.AdmitVerifiedAsync(id, "guest", Cancellation);
            await rooms.AdmitVerifiedAsync(id, "other", Cancellation);
            await rooms.SelectSeatAsync(id, "guest", PlayerPosition.North, Cancellation);
            using var gate = new ManualResetEventSlim();
            var leaving = Task.Run(async () =>
            {
                gate.Wait();
                return await rooms.LeaveAsync(id, "guest", Cancellation);
            });
            var seating = Task.Run(async () =>
            {
                gate.Wait();
                return await other.SelectSeatAsync(id, "other", PlayerPosition.North, Cancellation);
            });
            var bot = Task.Run(async () =>
            {
                gate.Wait();
                return await other.SetBotAsync(id, racing.HostUserId, PlayerPosition.North, "random", Cancellation);
            });
            gate.Set();
            await Task.WhenAll(leaving, seating, bot).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PrestartRoomStatus.Success, leaving.Result.Status);
            Assert.Contains(seating.Result.Status, new[] { PrestartRoomStatus.Success, PrestartRoomStatus.SeatOccupied });
            Assert.Contains(bot.Result.Status, new[] { PrestartRoomStatus.Success, PrestartRoomStatus.SeatOccupied });
            var current = (await rooms.FindPrestartAsync(id, Cancellation))!;
            Assert.DoesNotContain(current.Members, m => m.UserId == "guest");
            Assert.True((current.Members.Any(m => m.Seat == PlayerPosition.North) ? 1 : 0)
                + (current.Bots.ContainsKey(PlayerPosition.North) ? 1 : 0) <= 1);
            Assert.Equal(seating.Result.Status == PrestartRoomStatus.Success, current.Members.Any(m => m.UserId == "other" && m.Seat == PlayerPosition.North));
            Assert.Equal(bot.Result.Status == PrestartRoomStatus.Success, current.Bots.ContainsKey(PlayerPosition.North));
        }

        var cancelled = await create("cancel-host", 4);
        await redeem("cancel-guest", cancelled.Invitation!.Code);
        Assert.Equal(PrestartRoomStatus.Success, (await closure.CancelAsync(cancelled.Room!.RoomId, "cancel-host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.LeaveAsync(cancelled.Room.RoomId, "cancel-guest", Cancellation)).Status);
        var expired = await create("expire-host", 4);
        await redeem("expire-guest", expired.Invitation!.Code);
        clock.Advance(TimeSpan.FromHours(24));
        await closure.ExpireAsync(1000, Cancellation);
        Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(expired.Room!.RoomId, Cancellation))!.Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.LeaveAsync(expired.Room.RoomId, "expire-guest", Cancellation)).Status);
    }
}
