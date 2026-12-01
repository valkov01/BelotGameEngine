namespace Belot.WebApi.Tests;

using System.Security.Claims;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class CoordinatedMultiplayerStartTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryStartCoordinatesInvitationAndOwnedFailure()
    {
        var clock = new Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(Settings(), clock.Read, new SecureLobbyInvitationRandom());
        var coordinator = new InMemoryCoordinatedMultiplayerStart(registry, rooms);
        await ExerciseAsync(
            rooms,
            rooms,
            coordinator,
            registry,
            (host, max) => registry.CreateMultiplayerAsync(rooms, host, max),
            (room, user) => registry.RotateMultiplayerAsync(rooms, room, user),
            (user, credential) => registry.RedeemMultiplayerAsync(rooms, user, credential, true),
            clock);
    }

    internal static async Task ExerciseAsync(
        IMultiplayerPrestartRepository rooms,
        IMultiplayerRoomRepository legacy,
        ICoordinatedMultiplayerStart coordinator,
        ILobbyInvitationRegistry invitations,
        Func<string, int, Task<PrestartInvitationResult>> create,
        Func<string, string, Task<PrestartInvitationResult>> rotate,
        Func<string, string?, Task<PrestartRoomResult>> redeem,
        Clock clock)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var realtime = factory.Services.GetRequiredService<IMultiplayerRealtimePublisher>();
        var games = new MultiplayerGameService(
            legacy,
            rooms,
            new MultiplayerGameStore(new ConfigurationBuilder().Build()),
            NullLogger<MultiplayerGameService>.Instance,
            realtime,
            () => coordinator,
            () => throw new InvalidOperationException("Completion is not used by this test."));

        var missing = await rooms.CreatePrestartAsync("missing-host", 4, Cancellation);
        await PrepareAsync(rooms, missing.RoomId, "missing-host");
        Assert.Equal(MultiplayerGameServiceStatus.Conflict, (await games.StartPrestartAsync(Caller("missing-host"), missing.RoomId, Cancellation)).Status);
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(missing.RoomId, Cancellation))!.Status);

        var created = await create("host", 4);
        var roomId = created.Room!.RoomId;
        var invitation = created.Invitation!;
        Assert.Equal(MultiplayerGameServiceStatus.Forbidden, (await games.StartPrestartAsync(Caller("intruder"), roomId, Cancellation)).Status);
        Assert.Equal(MultiplayerGameServiceStatus.Conflict, (await games.StartPrestartAsync(Caller("host"), roomId, Cancellation)).Status);
        await PrepareAsync(rooms, roomId, "host");

        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var failing = new MultiplayerGameService(
            legacy,
            rooms,
            new MultiplayerGameStore(new ConfigurationBuilder().Build()),
            NullLogger<MultiplayerGameService>.Instance,
            realtime,
            () => coordinator,
            () => throw new InvalidOperationException("Completion is not used by this test."),
            _ =>
            {
                entered.Set();
                if (!proceed.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Initialization was not released.");
                }

                throw new InvalidOperationException("Simulated initialization failure.");
            });
        var initializing = Task.Run(() => failing.StartPrestartAsync(Caller("host"), roomId, Cancellation));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
            Assert.Equal(PrestartRoomStatus.LobbyClosed, (await redeem("late", invitation.Code)).Status);
            Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await rotate(roomId, "host")).Status);
            Assert.Equal(MultiplayerGameServiceStatus.Conflict, (await games.StartPrestartAsync(Caller("host"), roomId, Cancellation)).Status);
            Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.FinishPrestartAsync(roomId, "host", false, Cancellation)).Status);
            Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await invitations.ResolveByLinkTokenAsync(invitation.LinkToken)).Status);
        }
        finally
        {
            proceed.Set();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await initializing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
        Assert.Equal(invitation.Invitation, await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, "host", PlayerPosition.West, null, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await redeem("second-guest", invitation.Code)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, "second-guest", PlayerPosition.West, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, "second-guest", true, Cancellation)).Status);

        var begin = await coordinator.BeginAsync(roomId, "host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, begin.Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await coordinator.FinishAsync(begin.Lease! with { AttemptId = Guid.NewGuid() }, false, Cancellation)).Status);
        Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
        Assert.Equal(PrestartRoomStatus.Success, (await coordinator.FinishAsync(begin.Lease!, false, Cancellation)).Status);

        var starts = await Task.WhenAll(
            games.StartPrestartAsync(Caller("host"), roomId, Cancellation),
            games.StartPrestartAsync(Caller("host"), roomId, Cancellation));
        Assert.All(starts, start => Assert.Equal(MultiplayerGameServiceStatus.Success, start.Status));
        Assert.Equal(MultiplayerRoomStatus.Started, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
        var closed = await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId);
        Assert.NotNull(closed!.AdmissionClosedAt);
        Assert.Null(closed.ReservationExpiresAt);
        Assert.Equal(LobbyInvitationResolveStatus.AdmissionClosed, (await invitations.ResolveByCodeAsync(invitation.Code)).Status);
        clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(closed, await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
        Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await rotate(roomId, "host")).Status);

        var slow = await create("slow-host", 4);
        await PrepareAsync(rooms, slow.Room!.RoomId, "slow-host");
        var slowBegin = await coordinator.BeginAsync(slow.Room.RoomId, "slow-host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, slowBegin.Status);
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(PrestartRoomStatus.Success, (await coordinator.FinishAsync(slowBegin.Lease!, true, Cancellation)).Status);
        var slowInvitation = await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, slow.Room.RoomId);
        Assert.NotNull(slowInvitation!.AdmissionClosedAt);
        Assert.Null(slowInvitation.ReservationExpiresAt);

        var expired = await create("expired-host", 4);
        await PrepareAsync(rooms, expired.Room!.RoomId, "expired-host");
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(MultiplayerGameServiceStatus.Conflict, (await games.StartPrestartAsync(Caller("expired-host"), expired.Room.RoomId, Cancellation)).Status);
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(expired.Room.RoomId, Cancellation))!.Status);
        Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, expired.Room.RoomId));

        var crossing = await create("crossing-host", 4);
        await PrepareAsync(rooms, crossing.Room!.RoomId, "crossing-host");
        var reads = 0;
        clock.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                clock.Advance(TimeSpan.FromHours(24));
            }
        };
        try
        {
            Assert.Equal(PrestartRoomStatus.InvitationUnavailable, (await coordinator.BeginAsync(crossing.Room.RoomId, "crossing-host", Cancellation)).Status);
        }
        finally
        {
            clock.OnRead = null;
        }

        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(crossing.Room.RoomId, Cancellation))!.Status);

        var explicitlyClosed = await create("closed-host", 4);
        await PrepareAsync(rooms, explicitlyClosed.Room!.RoomId, "closed-host");
        await invitations.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, explicitlyClosed.Room.RoomId);
        Assert.Equal(MultiplayerGameServiceStatus.Conflict, (await games.StartPrestartAsync(Caller("closed-host"), explicitlyClosed.Room.RoomId, Cancellation)).Status);
    }

    internal static LobbyInvitationSettings Settings() => LobbyInvitationSettings.Create(new LobbyInvitationOptions
    {
        CurrentKeyId = "test",
        Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
    });

    internal static async Task PrepareAsync(IMultiplayerPrestartRepository rooms, string roomId, string host)
    {
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.AdmitVerifiedAsync(roomId, "guest", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, "guest", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, host, true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, "guest", true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, host, PlayerPosition.East, "random", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, host, PlayerPosition.West, "random", Cancellation)).Status);
    }

    private static ClaimsPrincipal Caller(string userId) =>
        new(new ClaimsIdentity(new[] { new Claim("sub", userId) }, "test"));

    internal sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).Ticks;

        public Action? OnRead { get; set; }

        public DateTimeOffset Read()
        {
            this.OnRead?.Invoke();
            return new DateTimeOffset(Interlocked.Read(ref this.ticks), TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => this.Read();

        public void Advance(TimeSpan duration) => Interlocked.Add(ref this.ticks, duration.Ticks);
    }
}
