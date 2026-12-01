namespace Belot.WebApi.Tests;

using System.Security.Claims;

using Belot.Engine.GameMechanics;
using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class CoordinatedMultiplayerCompletionTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryEngineCompletionReleasesAndRetries()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(
            CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        var start = new InMemoryCoordinatedMultiplayerStart(registry, rooms);
        var completion = new InMemoryCoordinatedMultiplayerCompletion(registry, rooms);
        await ExerciseAsync(
            rooms,
            rooms,
            start,
            completion,
            registry,
            (host, max) => registry.CreateMultiplayerAsync(rooms, host, max));
        var fixedRooms = new InMemoryMultiplayerRoomRepository(clock);
        var fixedRegistry = new InMemoryLobbyInvitationRegistry(
            CoordinatedMultiplayerClosureTests.Settings(), clock.Read, new CoordinatedMultiplayerClosureTests.FixedCodeRandom());
        await QuarantineAsync(
            fixedRooms,
            new InMemoryCoordinatedMultiplayerStart(fixedRegistry, fixedRooms),
            new InMemoryCoordinatedMultiplayerCompletion(fixedRegistry, fixedRooms),
            fixedRegistry,
            clock,
            (host, max) => fixedRegistry.CreateMultiplayerAsync(fixedRooms, host, max));
    }

    internal static async Task ExerciseAsync(
        IMultiplayerPrestartRepository rooms,
        IMultiplayerRoomRepository legacy,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerCompletion completion,
        ILobbyInvitationRegistry invitations,
        Func<string, int, Task<PrestartInvitationResult>> create)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var realtime = factory.Services.GetRequiredService<IMultiplayerRealtimePublisher>();
        foreach (var bots in new[] { false, true })
        {
            var created = await create(bots ? "bot-host" : "human-host", 4);
            var roomId = created.Room!.RoomId;
            var members = new Dictionary<PlayerPosition, string>
            {
                [PlayerPosition.South] = created.Room.HostUserId,
                [PlayerPosition.North] = bots ? "bot-guest" : "human-north",
            };
            if (!bots)
            {
                members[PlayerPosition.East] = "human-east";
                members[PlayerPosition.West] = "human-west";
            }

            foreach (var (seat, user) in members.Where(member => member.Key != PlayerPosition.South))
            {
                Assert.Equal(PrestartRoomStatus.Success, (await rooms.AdmitVerifiedAsync(roomId, user, Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(roomId, user, seat, Cancellation)).Status);
            }

            foreach (var user in members.Values)
            {
                Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(roomId, user, true, Cancellation)).Status);
            }

            if (bots)
            {
                Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, created.Room.HostUserId, PlayerPosition.East, "skilled", Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetBotAsync(roomId, created.Room.HostUserId, PlayerPosition.West, "skilled", Cancellation)).Status);
            }

            var store = new MultiplayerGameStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Multiplayer:Games:CompletedRetentionMinutes"] = "1",
            }).Build());
            var retry = new FailingCompletion(completion);
            var service = new MultiplayerGameService(
                legacy,
                rooms,
                store,
                NullLogger<MultiplayerGameService>.Instance,
                realtime,
                () => start,
                () => retry,
                room => SeededGame(room, bots ? 189 : 271));
            Assert.Equal(MultiplayerGameServiceStatus.Success, (await service.StartPrestartAsync(Caller(created.Room.HostUserId), roomId, Cancellation)).Status);
            var game = store.Find(roomId)!;
            Assert.Equal(PrestartRoomStatus.LobbyClosed, await completion.CompleteAsync(game, Cancellation));
            var stopped = SeededGame(game.Room, 43);
            stopped.RequiresCompletionRelease = true;
            stopped.Match.Stop();
            Assert.Equal(PrestartRoomStatus.LobbyClosed, await completion.CompleteAsync(stopped, Cancellation));
            Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
            var sawEarlierDeal = false;
            MultiplayerGameActionRequest? finalRequest = null;
            string? finalUser = null;
            MultiplayerGameActionResponse? finalResponse = null;
            for (var index = 0; index < 2000 && !game.Match.IsFinished; index++)
            {
                var seat = game.Match.ToMove;
                Assert.True(members.TryGetValue(seat, out var user), $"Unexpected bot decision at {seat}.");
                var snapshot = (await service.GetSnapshotAsync(Caller(user!), roomId, Cancellation)).Snapshot!;
                var action = Action(snapshot, index);
                var result = await service.SubmitActionAsync(Caller(user!), roomId, action, Cancellation);
                Assert.Equal(MultiplayerGameServiceStatus.Success, result.Status);
                if (!game.Match.IsFinished)
                {
                    if (result.ActionResponse!.Events.Any(item => item.Type == "deal-ended"))
                    {
                        sawEarlierDeal = true;
                        Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
                        Assert.Equal(0, retry.Attempts);
                    }
                }
                else
                {
                    finalRequest = action;
                    finalUser = user;
                    finalResponse = result.ActionResponse;
                }
            }

            Assert.True(game.Match.IsFinished);
            Assert.True(sawEarlierDeal);
            Assert.NotNull(finalResponse!.State.Winner);
            Assert.True(finalResponse.State.IsFinished);
            if (bots)
            {
                Assert.Contains(finalResponse.Events, item => item.Automatic == true && item.Seat is "East" or "West");
            }

            Assert.Equal(1, retry.Attempts);
            Assert.True(game.CompletionReleasePending);
            Assert.NotNull(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
            store.RemoveExpiredCompletedGames(DateTimeOffset.UtcNow.AddDays(1));
            Assert.Same(game, store.Find(roomId));
            Assert.Equal(MultiplayerGameServiceStatus.Forbidden, (await service.GetSnapshotAsync(Caller("intruder"), roomId, Cancellation)).Status);
            var snapshotWhileUnavailable = await service.GetSnapshotAsync(Caller(finalUser!), roomId, Cancellation);
            Assert.True(snapshotWhileUnavailable.Snapshot!.State.IsFinished);
            Assert.True(game.CompletionReleasePending);
            retry.Available = true;
            var requests = Enumerable.Range(0, 4)
                .Select(_ => service.SubmitActionAsync(Caller(finalUser!), roomId, finalRequest, Cancellation)).ToArray();
            var results = await Task.WhenAll(requests);
            Assert.All(results, result => Assert.Equal(MultiplayerGameServiceStatus.Success, result.Status));
            Assert.All(results, result => Assert.Equal(finalResponse.Revision, result.ActionResponse!.Revision));
            Assert.False(game.CompletionReleasePending);
            Assert.Null(await invitations.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
            var finalSnapshot = await service.GetSnapshotAsync(Caller(members[PlayerPosition.North]), roomId, Cancellation);
            Assert.Equal(MultiplayerGameServiceStatus.Success, finalSnapshot.Status);
            Assert.Equal(finalResponse.State.Winner, finalSnapshot.Snapshot!.State.Winner);
            Assert.Equal(finalResponse.State.SouthNorthPoints, finalSnapshot.Snapshot.State.SouthNorthPoints);
            Assert.Equal(finalResponse.State.EastWestPoints, finalSnapshot.Snapshot.State.EastWestPoints);
            var repeated = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => completion.CompleteAsync(game, Cancellation)));
            Assert.All(repeated, result => Assert.Equal(PrestartRoomStatus.Success, result));
        }
    }

    internal static async Task QuarantineAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerCompletion completion,
        ILobbyInvitationRegistry registry,
        CoordinatedMultiplayerStartTests.Clock clock,
        Func<string, int, Task<PrestartInvitationResult>> create)
    {
        var room = await create("quarantine-completion-host", 4);
        var lobby = room.Room!;
        var game = FinishedGame(MultiplayerPrestartRules.ToGameplayRoom(lobby));
        Assert.Equal(PrestartRoomStatus.LobbyClosed, await completion.CompleteAsync(game, Cancellation));
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, lobby.RoomId, "quarantine-completion-host");
        var lease = await start.BeginAsync(lobby.RoomId, "quarantine-completion-host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(lease.Lease!, true, Cancellation)).Status);
        var completions = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => completion.CompleteAsync(game, Cancellation)));
        Assert.All(completions, result => Assert.Equal(PrestartRoomStatus.Success, result));
        Assert.Null(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, lobby.RoomId));
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await create("quarantine-next", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        var reused = await create("quarantine-next", 4);
        Assert.Equal(room.Invitation!.Code, reused.Invitation!.Code);
        Assert.Equal(PrestartRoomStatus.Success, await completion.CompleteAsync(game, Cancellation));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, reused.Room!.RoomId));
    }

    internal static ActiveMultiplayerGame FinishedGame(MultiplayerRoom room)
    {
        var match = new BelotMatch(options: new BelotMatchOptions { Random = new Random(582) });
        var players = Enumerable.Range(0, 4).Select(_ => BotProfiles.Create("skilled")).ToArray();
        match.Start();
        for (var i = 0; i < 10000 && !match.IsFinished; i++)
        {
            var seat = match.ToMove;
            Assert.Equal(BelotActResult.Ok, match.Act(seat, players[seat.Index()].Decide(match.GetView(seat))));
        }

        Assert.True(match.IsFinished);
        return new ActiveMultiplayerGame(room.RoomId, room, match, new Dictionary<string, string>(), new IPlayer?[4])
        {
            RequiresCompletionRelease = true,
        };
    }

    private static ActiveMultiplayerGame SeededGame(MultiplayerRoom room, int seed)
    {
        var players = new IPlayer?[4];
        var bots = new Dictionary<string, string>();
        var humans = PlayerPosition.Unknown;
        foreach (var seat in room.Seats)
        {
            if (seat.OwnerUserId is not null)
            {
                humans |= seat.Position;
            }
            else
            {
                bots.Add(seat.Position.ToString(), seat.BotProfileId!);
                players[seat.Position.Index()] = BotProfiles.Create(seat.BotProfileId!);
            }
        }

        var match = new BelotMatch(options: new BelotMatchOptions { Random = new Random(seed), HumanSeats = humans });
        match.Start();
        return new ActiveMultiplayerGame(room.RoomId, room, match, bots, players);
    }

    internal static MultiplayerGameActionRequest Action(MultiplayerGameSnapshotDto snapshot, int index) =>
        snapshot.State.Decision switch
        {
            "Bid" => new MultiplayerGameActionRequest
            {
                ExpectedRevision = snapshot.Revision,
                IdempotencyKey = index.ToString(),
                Bid = snapshot.State.AvailableBids.FirstOrDefault(bid => bid != "Pass") ?? "Pass",
            },
            "Announce" => new MultiplayerGameActionRequest
            {
                ExpectedRevision = snapshot.Revision,
                IdempotencyKey = index.ToString(),
                Announces = snapshot.State.AvailableAnnounces.Select(item => new AnnounceRequest { Type = item.Type, Card = item.Card }).ToArray(),
            },
            "PlayCard" => new MultiplayerGameActionRequest
            {
                ExpectedRevision = snapshot.Revision,
                IdempotencyKey = index.ToString(),
                Card = snapshot.State.PlayableCards[0],
                Belote = snapshot.State.BeloteCards.Contains(snapshot.State.PlayableCards[0]),
            },
            _ => throw new InvalidOperationException("Unexpected decision."),
        };

    private static ClaimsPrincipal Caller(string user) => new(new ClaimsIdentity(new[] { new Claim("sub", user) }, "test"));

    private sealed class FailingCompletion(ICoordinatedMultiplayerCompletion inner) : ICoordinatedMultiplayerCompletion
    {
        public bool Available { get; set; }

        public int Attempts { get; private set; }

        public Task<PrestartRoomStatus> CompleteAsync(ActiveMultiplayerGame game, CancellationToken cancellationToken)
        {
            this.Attempts++;
            if (!this.Available)
            {
                throw new LobbyInvitationStorageException("Simulated storage failure.");
            }

            return inner.CompleteAsync(game, cancellationToken);
        }
    }
}
