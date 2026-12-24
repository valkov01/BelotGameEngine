namespace Belot.WebApi.Tests;

using System.Security.Claims;

using Belot.Engine.GameMechanics;
using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class MultiplayerMaintenanceTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryMaintenanceAndDeadlines()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(
            CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        await ExerciseAsync(
            rooms,
            new InMemoryCoordinatedMultiplayerStart(registry, rooms),
            new InMemoryCoordinatedMultiplayerClosure(registry, rooms),
            new InMemoryCoordinatedMultiplayerCompletion(registry, rooms),
            registry,
            (host, max) => registry.CreateMultiplayerAsync(rooms, host, max),
            clock);
    }

    [Fact]
    public async Task BackgroundExpirationHonorsQuarantine()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new InMemoryMultiplayerRoomRepository(clock);
        var registry = new InMemoryLobbyInvitationRegistry(
            CoordinatedMultiplayerClosureTests.Settings(), clock.Read, new CoordinatedMultiplayerClosureTests.FixedCodeRandom());
        var closure = new InMemoryCoordinatedMultiplayerClosure(registry, rooms);
        await ExerciseQuarantineAsync(rooms, closure, (host, max) => registry.CreateMultiplayerAsync(rooms, host, max), clock);
    }

    [Fact]
    public async Task DisabledAndShutdownDoNotResolveOrOverlap()
    {
        var clock = TimeProvider.System;
        var disabled = NewService(clock, NewStore(), () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), enabled: false);
        await disabled.StartAsync(Cancellation);
        await disabled.RunOnceAsync(Cancellation);
        await disabled.StopAsync(Cancellation);

        var blocking = new BlockingClosure();
        var service = NewService(clock, NewStore(), () => blocking, () => throw new InvalidOperationException());
        await service.StartAsync(Cancellation);
        await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var waiting = new CancellationTokenSource();
        var second = service.RunOnceAsync(waiting.Token);
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await service.StopAsync(Cancellation).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, blocking.Attempts);
    }

    [Fact]
    public async Task ConfiguredApplicationRunsMaintenance()
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        using var root = new ApiFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Multiplayer:Maintenance:Enabled"] = "true",
                ["Multiplayer:Maintenance:Interval"] = "00:00:01",
                ["LobbyInvitations:CurrentKeyId"] = "test",
                ["LobbyInvitations:Keys:test"] = Convert.ToBase64String(new byte[32]),
            }));
            builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        });
        using var client = factory.CreateClient();
        var registry = (InMemoryLobbyInvitationRegistry)factory.Services.GetRequiredService<ILobbyInvitationRegistry>();
        var rooms = factory.Services.GetRequiredService<InMemoryMultiplayerRoomRepository>();
        var room = await registry.CreateMultiplayerAsync(rooms, "hosted-maintenance", 4);
        clock.Advance(TimeSpan.FromHours(24));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await rooms.FindPrestartAsync(room.Room!.RoomId, timeout.Token))!.Status != MultiplayerRoomStatus.Expired)
        {
            await Task.Delay(20, timeout.Token);
        }

        Assert.Null(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, room.Room!.RoomId));
    }

    internal static async Task ExerciseAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerClosure closure,
        ICoordinatedMultiplayerCompletion completion,
        ILobbyInvitationRegistry registry,
        Func<string, int, Task<PrestartInvitationResult>> create,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        var waiting = await create("maintenance-waiting", 4);
        var waiting2 = await create("maintenance-waiting-2", 4);
        var id = waiting.Room!.RoomId;
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.AdmitVerifiedAsync(id, "guest", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SelectSeatAsync(id, "guest", PlayerPosition.North, Cancellation)).Status);
        var starting = await create("maintenance-starting", 4);
        var startingFinished = await create("maintenance-starting-finished", 4);
        var running = await create("maintenance-running", 4);
        var stoppedRoom = await create("maintenance-stopped", 4);
        var finished = await create("maintenance-finished", 4);
        foreach (var room in new[] { starting.Room!, startingFinished.Room!, running.Room!, stoppedRoom.Room!, finished.Room! })
        {
            await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, room.RoomId, room.HostUserId);
        }

        var startingLease = await start.BeginAsync(starting.Room!.RoomId, starting.Room.HostUserId, Cancellation);
        var startingFinishedLease = await start.BeginAsync(startingFinished.Room!.RoomId, startingFinished.Room.HostUserId, Cancellation);
        var runningLease = await start.BeginAsync(running.Room!.RoomId, running.Room.HostUserId, Cancellation);
        var stoppedLease = await start.BeginAsync(stoppedRoom.Room!.RoomId, stoppedRoom.Room.HostUserId, Cancellation);
        var finishedLease = await start.BeginAsync(finished.Room!.RoomId, finished.Room.HostUserId, Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, startingLease.Status);
        Assert.Equal(PrestartRoomStatus.Success, startingFinishedLease.Status);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(runningLease.Lease!, true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(stoppedLease.Lease!, true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(finishedLease.Lease!, true, Cancellation)).Status);

        var game = CoordinatedMultiplayerCompletionTests.FinishedGame(MultiplayerPrestartRules.ToGameplayRoom(finished.Room));
        game.MarkCompleted();
        var store = NewStore();
        Assert.True(store.TryAdd(game));
        var flaky = new FlakyCompletion(completion);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => flaky.CompleteAsync(game, Cancellation));
        Assert.True(game.CompletionReleasePending);

        var runningMatch = new BelotMatch();
        runningMatch.Start();
        var live = new ActiveMultiplayerGame(running.Room.RoomId, MultiplayerPrestartRules.ToGameplayRoom(running.Room), runningMatch, new Dictionary<string, string>(), new IPlayer?[4])
        {
            RequiresCompletionRelease = true,
        };
        live.MarkCompleted();
        Assert.True(store.TryAdd(live));
        var stoppedMatch = new BelotMatch();
        stoppedMatch.Start();
        stoppedMatch.Stop();
        var stopped = new ActiveMultiplayerGame(stoppedRoom.Room.RoomId, MultiplayerPrestartRules.ToGameplayRoom(stoppedRoom.Room), stoppedMatch, new Dictionary<string, string>(), new IPlayer?[4])
        {
            RequiresCompletionRelease = true,
        };
        stopped.MarkCompleted();
        Assert.True(store.TryAdd(stopped));
        var premature = CoordinatedMultiplayerCompletionTests.FinishedGame(MultiplayerPrestartRules.ToGameplayRoom(startingFinished.Room));
        premature.MarkCompleted();
        Assert.True(store.TryAdd(premature));

        var service = NewService(clock, store, () => closure, () => flaky, batchSize: 1);
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartRoomStatus.Success, (await rooms.SetPrestartReadyAsync(id, "guest", true, Cancellation)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        var before = (await rooms.FindPrestartAsync(id, Cancellation))!;
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.SelectSeatAsync(id, "guest", PlayerPosition.East, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.SetPrestartReadyAsync(id, "guest", false, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.SetBotAsync(id, "maintenance-waiting", PlayerPosition.West, "random", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await rooms.LeaveAsync(id, "guest", Cancellation)).Status);
        var after = (await rooms.FindPrestartAsync(id, Cancellation))!;
        Assert.Equal(before.Members, after.Members);
        Assert.Equal(before.Bots, after.Bots);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, before.Status);

        await game.Gate.WaitAsync(Cancellation);
        try
        {
            await service.RunOnceAsync(Cancellation);
            Assert.True(game.CompletionReleasePending);
            var states = new[] { id, waiting2.Room!.RoomId };
            var expired = 0;
            foreach (var roomId in states)
            {
                if ((await rooms.FindPrestartAsync(roomId, Cancellation))!.Status == MultiplayerRoomStatus.Expired)
                {
                    expired++;
                }
            }

            Assert.Equal(1, expired);
        }
        finally
        {
            game.Gate.Release();
        }

        flaky.Available = true;
        var background = NewService(clock, store, () => closure, () => flaky, batchSize: 1, interval: TimeSpan.FromMilliseconds(10));
        await background.StartAsync(Cancellation);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (game.CompletionReleasePending
                || (await rooms.FindPrestartAsync(waiting2.Room!.RoomId, timeout.Token))!.Status != MultiplayerRoomStatus.Expired
                || (await rooms.FindPrestartAsync(id, timeout.Token))!.Status != MultiplayerRoomStatus.Expired)
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            await background.StopAsync(Cancellation);
        }

        Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(id, Cancellation))!.Status);
        Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(waiting2.Room!.RoomId, Cancellation))!.Status);
        Assert.Null(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, id));
        Assert.False(game.CompletionReleasePending);
        Assert.Null(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, finished.Room.RoomId));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, starting.Room.RoomId));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, startingFinished.Room.RoomId));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, running.Room.RoomId));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, stoppedRoom.Room.RoomId));
        Assert.True(live.CompletionReleasePending);
        Assert.True(stopped.CompletionReleasePending);
        Assert.True(premature.CompletionReleasePending);
        Assert.True(flaky.Attempts >= 2);

        await ExerciseFairnessAsync(rooms, start, closure, completion, create, clock);
        await ExerciseConcurrentGameplayAsync(rooms, start, closure, completion, create, clock);
    }

    internal static async Task ExerciseFairnessAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerClosure closure,
        ICoordinatedMultiplayerCompletion completion,
        Func<string, int, Task<PrestartInvitationResult>> create,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        var store = NewStore();
        var games = new List<ActiveMultiplayerGame>();
        for (var i = 0; i < 3; i++)
        {
            var room = (await create($"fair-{i}", 4)).Room!;
            await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, room.RoomId, room.HostUserId);
            var lease = await start.BeginAsync(room.RoomId, room.HostUserId, Cancellation);
            Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(lease.Lease!, true, Cancellation)).Status);
            var game = CoordinatedMultiplayerCompletionTests.FinishedGame(MultiplayerPrestartRules.ToGameplayRoom(room));
            game.MarkCompleted();
            Assert.True(store.TryAdd(game));
            games.Add(game);
        }

        games.Sort((a, b) => string.CompareOrdinal(a.GameId, b.GameId));
        var failing = new SelectedFailureCompletion(completion, games[0].GameId);
        var service = NewService(clock, store, () => closure, () => failing, 1);
        await service.RunOnceAsync(Cancellation);
        Assert.Equal(new[] { games[0].GameId }, failing.Attempts);
        await service.RunOnceAsync(Cancellation);
        Assert.Equal(new[] { games[0].GameId, games[1].GameId }, failing.Attempts);
        await service.RunOnceAsync(Cancellation);
        Assert.Equal(new[] { games[0].GameId, games[1].GameId, games[2].GameId }, failing.Attempts);
        Assert.True(games[0].CompletionReleasePending);
        Assert.False(games[1].CompletionReleasePending);
        Assert.False(games[2].CompletionReleasePending);
        await service.RunOnceAsync(Cancellation);
        Assert.Equal(games[0].GameId, failing.Attempts[3]);
        await games[0].Gate.WaitAsync(Cancellation);
        try
        {
            await service.RunOnceAsync(Cancellation).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, failing.Attempts.Count);
        }
        finally
        {
            games[0].Gate.Release();
        }
    }

    internal static async Task ExerciseConcurrentGameplayAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerStart start,
        ICoordinatedMultiplayerClosure closure,
        ICoordinatedMultiplayerCompletion completion,
        Func<string, int, Task<PrestartInvitationResult>> create,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        var pendingRoom = (await create("parallel-complete", 4)).Room!;
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, pendingRoom.RoomId, pendingRoom.HostUserId);
        var lease = await start.BeginAsync(pendingRoom.RoomId, pendingRoom.HostUserId, Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, (await start.FinishAsync(lease.Lease!, true, Cancellation)).Status);
        var pending = CoordinatedMultiplayerCompletionTests.FinishedGame(MultiplayerPrestartRules.ToGameplayRoom(pendingRoom));
        pending.MarkCompleted();
        var store = NewStore();
        Assert.True(store.TryAdd(pending));
        var lobby = (await create("parallel-host", 4)).Room!;
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, lobby.RoomId, lobby.HostUserId);

        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var service = new MultiplayerGameService(
            (IMultiplayerRoomRepository)rooms,
            rooms,
            store,
            NullLogger<MultiplayerGameService>.Instance,
            factory.Services.GetRequiredService<IMultiplayerRealtimePublisher>(),
            () => start,
            () => completion);
        var maintenance = NewService(clock, store, () => closure, () => completion, 1);
        Assert.Equal(MultiplayerGameServiceStatus.Success, (await service.StartPrestartAsync(Caller("parallel-host"), lobby.RoomId, Cancellation)).Status);
        var active = store.Find(lobby.RoomId)!;
        var moves = 0;
        for (var i = 0; i < 20 && !active.Match.IsFinished; i++)
        {
            var user = active.Room.Members.Single(member => member.Seat == active.Match.ToMove).UserId;
            var snapshot = (await service.GetSnapshotAsync(Caller(user), lobby.RoomId, Cancellation)).Snapshot!;
            var request = CoordinatedMultiplayerCompletionTests.Action(snapshot, i);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var play = Task.Run(async () =>
            {
                await go.Task;
                return await service.SubmitActionAsync(Caller(user), lobby.RoomId, request, Cancellation);
            });
            var sweep = Task.Run(async () =>
            {
                await go.Task;
                await maintenance.RunOnceAsync(Cancellation);
            });
            go.SetResult();
            await Task.WhenAll(play, sweep).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(MultiplayerGameServiceStatus.Success, (await play).Status);
            moves++;
        }

        Assert.True(moves > 0);
        Assert.False(pending.CompletionReleasePending);
        Assert.True(active.CompletionReleasePending);
    }

    internal static async Task ExerciseQuarantineAsync(
        IMultiplayerPrestartRepository rooms,
        ICoordinatedMultiplayerClosure closure,
        Func<string, int, Task<PrestartInvitationResult>> create,
        CoordinatedMultiplayerStartTests.Clock clock)
    {
        var original = await create("quarantine-maintenance-host", 4);
        Assert.Equal(PrestartInvitationStatus.Success, original.Status);
        clock.Advance(TimeSpan.FromHours(24));
        var service = NewService(clock, NewStore(), () => closure, () => throw new InvalidOperationException(), 1, TimeSpan.FromMilliseconds(10));
        await service.StartAsync(Cancellation);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((await rooms.FindPrestartAsync(original.Room!.RoomId, timeout.Token))!.Status != MultiplayerRoomStatus.Expired)
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            await service.StopAsync(Cancellation);
        }

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await create("next", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(original.Invitation!.Code, (await create("next", 4)).Invitation!.Code);
    }

    private static MultiplayerGameStore NewStore() => new(new ConfigurationBuilder().Build());

    private static ClaimsPrincipal Caller(string user) => new(new ClaimsIdentity(new[] { new Claim("sub", user) }, "test"));

    private static MultiplayerMaintenanceService NewService(
        TimeProvider clock,
        MultiplayerGameStore store,
        Func<ICoordinatedMultiplayerClosure> closure,
        Func<ICoordinatedMultiplayerCompletion> completion,
        int batchSize = 32,
        TimeSpan? interval = null,
        bool enabled = true) =>
        new(
            Options.Create(new MultiplayerMaintenanceOptions
            {
                Enabled = enabled,
                Interval = interval ?? TimeSpan.FromSeconds(60),
                BatchSize = batchSize,
            }),
            clock,
            store,
            closure,
            completion,
            NullLogger<MultiplayerMaintenanceService>.Instance);

    private sealed class FlakyCompletion(ICoordinatedMultiplayerCompletion inner) : ICoordinatedMultiplayerCompletion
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

    private sealed class BlockingClosure : ICoordinatedMultiplayerClosure
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts { get; private set; }

        public Task<PrestartRoomResult> CancelAsync(string roomId, string userId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<int> ExpireAsync(int maximumRooms, CancellationToken cancellationToken)
        {
            this.Attempts++;
            this.Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class SelectedFailureCompletion(ICoordinatedMultiplayerCompletion inner, string failureId) : ICoordinatedMultiplayerCompletion
    {
        public List<string> Attempts { get; } = new();

        public Task<PrestartRoomStatus> CompleteAsync(ActiveMultiplayerGame game, CancellationToken cancellationToken)
        {
            this.Attempts.Add(game.GameId);
            if (game.GameId == failureId)
            {
                throw new LobbyInvitationStorageException("Simulated storage failure.");
            }

            return inner.CompleteAsync(game, cancellationToken);
        }
    }
}
