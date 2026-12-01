namespace Belot.WebApi;

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;

using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>A private multiplayer game snapshot scoped to one authenticated seat.</summary>
public sealed record MultiplayerGameSnapshotDto(
    string GameId,
    long Revision,
    PlayerPosition YourSeat,
    GameStateDto State,
    int LastEventSequence = -1);

/// <summary>A successful multiplayer action and the public events it produced.</summary>
public sealed record MultiplayerGameActionResponse(
    long Revision,
    PlayerPosition YourSeat,
    GameStateDto State,
    IReadOnlyList<PublicGameEventDto> Events);

/// <summary>Public status of a request to resume pending automatic actions.</summary>
public sealed record MultiplayerAutomationResponse(long Revision, bool AutomationPending);

/// <summary>Explains a multiplayer action failure and the current revision when one is known.</summary>
public sealed record MultiplayerGameErrorDto(string Error, long? CurrentRevision);

/// <summary>Revision-checked action submitted by an authenticated room member.</summary>
public sealed record MultiplayerGameActionRequest
{
    /// <summary>The revision returned by the snapshot on which this action is based.</summary>
    public long ExpectedRevision { get; init; }

    /// <summary>A client-generated key reused verbatim when retrying this action.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The bid for a bidding decision.</summary>
    public string? Bid { get; init; }

    /// <summary>The offered declarations selected for an announcement decision.</summary>
    public IReadOnlyList<AnnounceRequest>? Announces { get; init; }

    /// <summary>The card for a card-play decision.</summary>
    public CardDto? Card { get; init; }

    /// <summary>Whether this card play claims a belote.</summary>
    public bool Belote { get; init; }

    internal GameActionRequest ToGameActionRequest() => new()
    {
        Bid = this.Bid,
        Announces = this.Announces,
        Card = this.Card,
        Belote = this.Belote,
    };
}

internal enum MultiplayerGameServiceStatus
{
    Success,
    Unauthorized,
    Forbidden,
    NotFound,
    InvalidRequest,
    Conflict,
    Gone,
    Unavailable,
}

internal sealed record MultiplayerGameServiceResult(
    MultiplayerGameServiceStatus Status,
    MultiplayerRoom? Room = null,
    MultiplayerGameSnapshotDto? Snapshot = null,
    MultiplayerGameActionResponse? ActionResponse = null,
    long? CurrentRevision = null,
    string? Error = null,
    bool AutomationPending = false);

internal interface IMultiplayerGameService
{
    bool IsGameAvailable(string roomId);

    Task<MultiplayerGameServiceResult> StartAsync(
        ClaimsPrincipal caller,
        string roomId,
        CancellationToken cancellationToken);

    Task<MultiplayerGameServiceResult> StartPrestartAsync(
        ClaimsPrincipal caller,
        string roomId,
        CancellationToken cancellationToken);

    Task<MultiplayerGameServiceResult> GetSnapshotAsync(
        ClaimsPrincipal caller,
        string gameId,
        CancellationToken cancellationToken);

    Task<MultiplayerGameServiceResult> SubmitActionAsync(
        ClaimsPrincipal caller,
        string gameId,
        MultiplayerGameActionRequest? request,
        CancellationToken cancellationToken);

    Task<MultiplayerAutomationServiceResult> ResumeAutomaticMovesAsync(
        ClaimsPrincipal caller,
        string gameId,
        CancellationToken cancellationToken);
}

internal sealed record MultiplayerAutomationServiceResult(
    MultiplayerGameServiceStatus Status,
    long? CurrentRevision = null,
    bool AutomationPending = false,
    string? Error = null);

public interface IMultiplayerGameRevisionProvider
{
    bool TryGetRevision(string gameId, out long revision);
}

internal sealed class MultiplayerGameStore : IMultiplayerGameRevisionProvider
{
    private readonly ConcurrentDictionary<string, ActiveMultiplayerGame> games = new(StringComparer.Ordinal);

    private readonly object sync = new();

    private readonly int maximumGames;

    private readonly TimeSpan completedRetention;

    public MultiplayerGameStore(IConfiguration configuration)
    {
        this.maximumGames = Math.Clamp(configuration.GetValue("Multiplayer:Games:MaximumActive", 200), 1, 10000);
        var retentionMinutes = Math.Clamp(
            configuration.GetValue("Multiplayer:Games:CompletedRetentionMinutes", 60),
            1,
            10080);
        this.completedRetention = TimeSpan.FromMinutes(retentionMinutes);
    }

    public bool HasCapacity
    {
        get
        {
            lock (this.sync)
            {
                this.RemoveExpiredCompletedGames();
                return this.games.Count < this.maximumGames;
            }
        }
    }

    public ActiveMultiplayerGame? Find(string gameId)
    {
        lock (this.sync)
        {
            this.RemoveExpiredCompletedGames();
            return this.games.TryGetValue(gameId, out var game) ? game : null;
        }
    }

    public bool TryGetRevision(string gameId, out long revision)
    {
        var game = this.Find(gameId);
        revision = game?.Revision ?? 0;
        return game is not null;
    }

    public bool TryAdd(ActiveMultiplayerGame game)
    {
        lock (this.sync)
        {
            this.RemoveExpiredCompletedGames();
            return this.games.Count < this.maximumGames && this.games.TryAdd(game.GameId, game);
        }
    }

    public bool Remove(string gameId, ActiveMultiplayerGame game)
    {
        lock (this.sync)
        {
            return ((ICollection<KeyValuePair<string, ActiveMultiplayerGame>>)this.games)
                .Remove(new KeyValuePair<string, ActiveMultiplayerGame>(gameId, game));
        }
    }

    internal IReadOnlyList<ActiveMultiplayerGame> PendingCompletionBatch(string? afterGameId, int maximum)
    {
        lock (this.sync)
        {
            var pending = this.games.Values
                .Where(game => game.CompletedAtUnixMilliseconds > 0 && game.CompletionReleasePending)
                .OrderBy(game => game.GameId, StringComparer.Ordinal)
                .ToArray();
            return pending.Where(game => string.CompareOrdinal(game.GameId, afterGameId) > 0)
                .Concat(pending.Where(game => string.CompareOrdinal(game.GameId, afterGameId) <= 0))
                .Take(maximum)
                .ToArray();
        }
    }

    private void RemoveExpiredCompletedGames()
    {
        this.RemoveExpiredCompletedGames(DateTimeOffset.UtcNow);
    }

    internal void RemoveExpiredCompletedGames(DateTimeOffset now)
    {
        lock (this.sync)
        {
            var nowMilliseconds = now.ToUnixTimeMilliseconds();
            foreach (var (gameId, game) in this.games)
            {
                var completedAt = game.CompletedAtUnixMilliseconds;
                if (completedAt > 0 && !game.CompletionReleasePending
                    && nowMilliseconds - completedAt >= this.completedRetention.TotalMilliseconds)
                {
                    ((ICollection<KeyValuePair<string, ActiveMultiplayerGame>>)this.games)
                        .Remove(new KeyValuePair<string, ActiveMultiplayerGame>(gameId, game));
                }
            }
        }
    }
}

internal sealed class ActiveMultiplayerGame
{
    public ActiveMultiplayerGame(
        string gameId,
        MultiplayerRoom room,
        BelotMatch match,
        IReadOnlyDictionary<string, string> bots,
        IPlayer?[] players)
    {
        this.GameId = gameId;
        this.Room = room;
        this.Match = match;
        this.Bots = bots;
        this.Players = players;
    }

    public string GameId { get; }

    public MultiplayerRoom Room { get; set; }

    public BelotMatch Match { get; }

    public IReadOnlyDictionary<string, string> Bots { get; }

    public IPlayer?[] Players { get; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public long Revision { get; set; }

    public Dictionary<string, IdempotencyRecord> IdempotencyRecords { get; } = new(StringComparer.Ordinal);

    public IdempotencyRecord? InitialAutomation { get; set; }

    public bool RequiresCompletionRelease { get; set; }

    private long completedAtUnixMilliseconds;

    private int completionReleased;

    public bool CompletionReleasePending => this.RequiresCompletionRelease && Volatile.Read(ref this.completionReleased) == 0;

    public long CompletedAtUnixMilliseconds => Interlocked.Read(ref this.completedAtUnixMilliseconds);

    public void MarkCompletionReleased() => Volatile.Write(ref this.completionReleased, 1);

    public void MarkCompleted() =>
        Interlocked.CompareExchange(
            ref this.completedAtUnixMilliseconds,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            0);
}

internal sealed class IdempotencyRecord(
    string userId,
    PlayerPosition submittingSeat,
    string fingerprint,
    MultiplayerGameActionResponse response,
    bool automationPending)
{
    public string UserId { get; } = userId;

    public PlayerPosition SubmittingSeat { get; } = submittingSeat;

    public string Fingerprint { get; } = fingerprint;

    public MultiplayerGameActionResponse Response { get; set; } = response;

    public bool AutomationPending { get; set; } = automationPending;
}

internal sealed class MultiplayerGameService : IMultiplayerGameService
{
    private const int MaximumAutomaticActionsPerRequest = 32;

    private readonly IMultiplayerRoomRepository rooms;

    private readonly IMultiplayerPrestartRepository prestartRooms;

    private readonly MultiplayerGameStore games;

    private readonly ILogger<MultiplayerGameService> logger;

    private readonly IMultiplayerRealtimePublisher realtime;

    private readonly Func<ICoordinatedMultiplayerStart> coordinatedStart;

    private readonly Func<ICoordinatedMultiplayerCompletion> coordinatedCompletion;

    private readonly Func<MultiplayerRoom, ActiveMultiplayerGame> createGame;

    private readonly SemaphoreSlim startGate = new(1, 1);

    public MultiplayerGameService(
        IMultiplayerRoomRepository rooms,
        IMultiplayerPrestartRepository prestartRooms,
        MultiplayerGameStore games,
        ILogger<MultiplayerGameService> logger,
        IMultiplayerRealtimePublisher realtime,
        Func<ICoordinatedMultiplayerStart> coordinatedStart,
        Func<ICoordinatedMultiplayerCompletion> coordinatedCompletion,
        Func<MultiplayerRoom, ActiveMultiplayerGame>? createGame = null)
    {
        this.rooms = rooms;
        this.prestartRooms = prestartRooms;
        this.games = games;
        this.logger = logger;
        this.realtime = realtime;
        this.coordinatedStart = coordinatedStart;
        this.coordinatedCompletion = coordinatedCompletion;
        this.createGame = createGame ?? CreateGame;
    }

    public bool IsGameAvailable(string roomId) => this.games.Find(roomId) is not null;

    public async Task<MultiplayerGameServiceResult> StartPrestartAsync(
        ClaimsPrincipal caller,
        string roomId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(caller, out var userId))
        {
            return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Unauthorized);
        }

        await this.startGate.WaitAsync(cancellationToken);
        try
        {
            var existing = await this.prestartRooms.FindPrestartAsync(roomId, cancellationToken);
            if (existing is null)
            {
                return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.NotFound);
            }

            if (!string.Equals(existing.HostUserId, userId, StringComparison.Ordinal))
            {
                return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Forbidden);
            }

            if (existing.Status == MultiplayerRoomStatus.Started)
            {
                var existingGame = this.games.Find(roomId);
                if (existingGame is null)
                {
                    return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Gone, Error: "The in-memory match is unavailable after a process restart.");
                }

                await existingGame.Gate.WaitAsync(cancellationToken);
                try
                {
                    return new MultiplayerGameServiceResult(
                        MultiplayerGameServiceStatus.Success,
                        MultiplayerPrestartRules.ToGameplayRoom(existing),
                        AutomationPending: existingGame.InitialAutomation?.AutomationPending == true);
                }
                finally
                {
                    existingGame.Gate.Release();
                }
            }

            if (!this.games.HasCapacity)
            {
                return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Unavailable, Error: "The multiplayer game capacity has been reached.");
            }

            var coordinator = this.coordinatedStart();
            var begin = await coordinator.BeginAsync(roomId, userId, cancellationToken);
            if (begin.Status != PrestartRoomStatus.Success || begin.Room is null || begin.Lease is null)
            {
                return new MultiplayerGameServiceResult(
                    begin.Status == PrestartRoomStatus.NotFound ? MultiplayerGameServiceStatus.NotFound
                    : begin.Status == PrestartRoomStatus.NotHost ? MultiplayerGameServiceStatus.Forbidden
                    : MultiplayerGameServiceStatus.Conflict,
                    Error: $"The lobby cannot start: {begin.Status}.");
            }

            ActiveMultiplayerGame? active = null;
            var added = false;
            var completed = false;
            try
            {
                active = this.createGame(MultiplayerPrestartRules.ToGameplayRoom(begin.Room));
                active.RequiresCompletionRelease = true;
                added = this.games.TryAdd(active);
                if (!added)
                {
                    return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Unavailable, Error: "The multiplayer game capacity has been reached.");
                }

                await active.Gate.WaitAsync(CancellationToken.None);
                try
                {
                    if (!active.Match.IsFinished && active.Players[active.Match.ToMove.Index()] is not null)
                    {
                        var hostSeat = active.Room.Members.Single(member => member.IsHost).Seat;
                        active.InitialAutomation = new IdempotencyRecord(
                            userId,
                            hostSeat,
                            string.Empty,
                            CreateActionResponse(active, hostSeat, Array.Empty<PublicGameEventDto>()),
                            true);
                    }

                    var finish = await coordinator.FinishAsync(begin.Lease, true, CancellationToken.None);
                    if (finish.Status != PrestartRoomStatus.Success || finish.Room is null)
                    {
                        return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Conflict, Error: "The lobby start could not be completed.");
                    }

                    completed = true;
                    active.Room = MultiplayerPrestartRules.ToGameplayRoom(finish.Room);
                    if (active.InitialAutomation is { } initial)
                    {
                        var automation = await this.ContinueAutomaticMovesAsync(active, initial.SubmittingSeat, initial, null, 0);
                        if (automation.Status != MultiplayerGameServiceStatus.Success)
                        {
                            this.logger.LogWarning("Multiplayer game {GameId} started with automatic moves pending.", roomId);
                        }
                    }

                    return new MultiplayerGameServiceResult(
                        MultiplayerGameServiceStatus.Success, active.Room,
                        AutomationPending: active.InitialAutomation?.AutomationPending == true);
                }
                finally
                {
                    active.Gate.Release();
                }
            }
            finally
            {
                if (!completed)
                {
                    var state = await this.prestartRooms.FindPrestartAsync(roomId, CancellationToken.None);
                    if (state?.Status != MultiplayerRoomStatus.Started)
                    {
                        if (added && active is not null)
                        {
                            this.games.Remove(roomId, active);
                        }

                        if (state?.Status == MultiplayerRoomStatus.Starting)
                        {
                            var rollback = await coordinator.FinishAsync(begin.Lease, false, CancellationToken.None);
                            if (rollback.Status != PrestartRoomStatus.Success)
                            {
                                this.logger.LogWarning("The owned multiplayer start could not be rolled back: {Status}.", rollback.Status);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            this.startGate.Release();
        }
    }

    public async Task<MultiplayerGameServiceResult> StartAsync(
        ClaimsPrincipal caller,
        string roomId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(caller, out var userId))
        {
            return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Unauthorized);
        }

        await this.startGate.WaitAsync(cancellationToken);
        try
        {
            var room = await this.rooms.FindAsync(roomId, cancellationToken);
            if (room is null)
            {
                return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.NotFound);
            }

            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Forbidden);
            }

            if (room.Status == MultiplayerRoomStatus.Started)
            {
                return this.games.Find(roomId) is not null
                    ? new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Success, room)
                    : new MultiplayerGameServiceResult(
                        MultiplayerGameServiceStatus.Gone,
                        Error: "The lobby started in an earlier process, but its in-memory match is unavailable.");
            }

            if (this.games.Find(roomId) is null && !this.games.HasCapacity)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Unavailable,
                    Error: "The multiplayer game capacity has been reached. Try again after a completed game expires.");
            }

            var begin = await this.rooms.BeginStartAsync(roomId, userId, cancellationToken);
            if (begin.Status != MultiplayerRoomRepositoryStatus.Success || begin.Room is null)
            {
                return MapRepositoryResult(begin);
            }

            var activeGame = this.games.Find(roomId);
            var createdHere = false;
            if (activeGame is null)
            {
                activeGame = CreateGame(begin.Room);
                createdHere = this.games.TryAdd(activeGame);
                if (!createdHere)
                {
                    activeGame = this.games.Find(roomId);
                }
            }

            if (activeGame is null)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Unavailable,
                    Error: "The multiplayer game capacity has been reached. Try again after a completed game expires.");
            }

            var complete = await this.rooms.CompleteStartAsync(roomId, userId, cancellationToken);
            if (complete.Status != MultiplayerRoomRepositoryStatus.Success || complete.Room is null)
            {
                if (createdHere)
                {
                    this.games.Remove(roomId, activeGame);
                }

                return MapRepositoryResult(complete);
            }

            activeGame.Room = complete.Room;
            return new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Success, complete.Room);
        }
        finally
        {
            this.startGate.Release();
        }
    }

    public async Task<MultiplayerGameServiceResult> GetSnapshotAsync(
        ClaimsPrincipal caller,
        string gameId,
        CancellationToken cancellationToken)
    {
        var access = await this.GetMemberRoomAsync(caller, gameId, cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Room!.Status != MultiplayerRoomStatus.Started)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "The lobby has not completed match initialization.");
        }

        var game = this.games.Find(gameId);
        if (game is null)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Gone,
                Error: "The in-memory match is unavailable after a process restart.");
        }

        await game.Gate.WaitAsync(cancellationToken);
        try
        {
            await this.TryReleaseCompletionAsync(game);
            var membership = access.Membership!;
            var state = ApiMapper.ToState(game.GameId, game.Bots, game.Match.GetView(membership.Seat));
            var cursor = this.realtime.GetGameCursor(game.GameId, game.Revision);
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Success,
                Snapshot: new MultiplayerGameSnapshotDto(
                    game.GameId,
                    game.Revision,
                    membership.Seat,
                    state,
                    cursor.Sequence));
        }
        finally
        {
            game.Gate.Release();
        }
    }

    public async Task<MultiplayerGameServiceResult> SubmitActionAsync(
        ClaimsPrincipal caller,
        string gameId,
        MultiplayerGameActionRequest? request,
        CancellationToken cancellationToken)
    {
        var access = await this.GetMemberRoomAsync(caller, gameId, cancellationToken);
        if (access.Result is not null)
        {
            return access.Result;
        }

        if (access.Room!.Status != MultiplayerRoomStatus.Started)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "The lobby has not completed match initialization.");
        }

        var game = this.games.Find(gameId);
        if (game is null)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Gone,
                Error: "The in-memory match is unavailable after a process restart.");
        }

        if (request is null || request.ExpectedRevision < 0
            || string.IsNullOrWhiteSpace(request.IdempotencyKey)
            || request.IdempotencyKey.Length > 128)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.InvalidRequest,
                Error: "Provide a non-negative expectedRevision and an idempotencyKey of 1 to 128 characters.");
        }

        await game.Gate.WaitAsync(cancellationToken);
        try
        {
            await this.TryReleaseCompletionAsync(game);
            var userId = access.UserId
                ?? throw new InvalidOperationException("An authorized multiplayer member has no authenticated user ID.");
            var membership = access.Membership!;
            var fingerprint = JsonSerializer.Serialize(request);
            if (game.IdempotencyRecords.TryGetValue(request.IdempotencyKey, out var previous))
            {
                if (!string.Equals(previous.UserId, userId, StringComparison.Ordinal)
                    || !string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return new MultiplayerGameServiceResult(
                        MultiplayerGameServiceStatus.Conflict,
                        CurrentRevision: game.Revision,
                        Error: "The idempotency key was already used for a different action.");
                }

                return previous.AutomationPending
                    ? await this.ContinueAutomaticMovesAsync(
                        game,
                        membership.Seat,
                        previous,
                        existingEvents: null,
                        previous.Response.Events.Count)
                    : new MultiplayerGameServiceResult(
                        MultiplayerGameServiceStatus.Success,
                        ActionResponse: previous.Response);
            }

            if (request.ExpectedRevision != game.Revision)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Conflict,
                    CurrentRevision: game.Revision,
                    Error: "The game revision is stale; read the current seat snapshot before acting.");
            }

            var match = game.Match;
            if (match.IsFinished)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Conflict,
                    CurrentRevision: game.Revision,
                    Error: "The match is finished.");
            }

            if (match.ToMove != membership.Seat)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Conflict,
                    CurrentRevision: game.Revision,
                    Error: "This authenticated seat is not currently to move.");
            }

            var before = match.GetView(membership.Seat);
            if (!GameService.TryBuildAction(before, request.ToGameActionRequest(), out var action, out var error))
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.InvalidRequest,
                    CurrentRevision: game.Revision,
                    Error: error);
            }

            var validation = match.Validate(membership.Seat, action);
            if (validation != BelotActResult.Ok)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.InvalidRequest,
                    CurrentRevision: game.Revision,
                    Error: validation.ToString());
            }

            var actResult = match.Act(membership.Seat, action);
            if (actResult != BelotActResult.Ok)
            {
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Conflict,
                    CurrentRevision: game.Revision,
                    Error: actResult.ToString());
            }

            game.Revision++;
            var accepted = new IdempotencyRecord(
                userId,
                membership.Seat,
                fingerprint,
                new MultiplayerGameActionResponse(
                    game.Revision,
                    membership.Seat,
                    ApiMapper.ToState(game.GameId, game.Bots, match.GetView(membership.Seat)),
                    Array.Empty<PublicGameEventDto>()),
                !match.IsFinished && game.Players[match.ToMove.Index()] is not null);
            game.IdempotencyRecords.Add(request.IdempotencyKey, accepted);

            var after = match.GetView(membership.Seat);
            var events = GameEventProjector.Project(before, after, membership.Seat, action, 0).ToList();
            accepted.Response = CreateActionResponse(game, membership.Seat, events);
            if (match.IsFinished)
            {
                game.MarkCompleted();
            }

            return await this.ContinueAutomaticMovesAsync(
                game,
                membership.Seat,
                accepted,
                events,
                0);
        }
        finally
        {
            game.Gate.Release();
        }
    }

    public async Task<MultiplayerAutomationServiceResult> ResumeAutomaticMovesAsync(
        ClaimsPrincipal caller,
        string gameId,
        CancellationToken cancellationToken)
    {
        var access = await this.GetMemberRoomAsync(caller, gameId, cancellationToken);
        if (access.Result is not null)
        {
            return new MultiplayerAutomationServiceResult(
                (MultiplayerGameServiceStatus)access.Result.Status,
                Error: access.Result.Error);
        }

        if (access.Room!.Status != MultiplayerRoomStatus.Started)
        {
            return new MultiplayerAutomationServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "The lobby has not completed match initialization.");
        }

        var game = this.games.Find(gameId);
        if (game is null)
        {
            return new MultiplayerAutomationServiceResult(
                MultiplayerGameServiceStatus.Gone,
                Error: "The in-memory match is unavailable after a process restart.");
        }

        await game.Gate.WaitAsync(cancellationToken);
        try
        {
            await this.TryReleaseCompletionAsync(game);
            var pending = game.InitialAutomation?.AutomationPending == true
                ? game.InitialAutomation
                : game.IdempotencyRecords.Values.FirstOrDefault(record => record.AutomationPending);
            if (pending is null)
            {
                return new MultiplayerAutomationServiceResult(
                    MultiplayerGameServiceStatus.Success,
                    CurrentRevision: game.Revision);
            }

            var result = await this.ContinueAutomaticMovesAsync(
                game,
                pending.SubmittingSeat,
                pending,
                existingEvents: null,
                pending.Response.Events.Count);
            return new MultiplayerAutomationServiceResult(
                result.Status,
                game.Revision,
                pending.AutomationPending,
                result.Error);
        }
        finally
        {
            game.Gate.Release();
        }
    }

    private async Task<MultiplayerGameServiceResult> ContinueAutomaticMovesAsync(
        ActiveMultiplayerGame game,
        PlayerPosition submittingSeat,
        IdempotencyRecord record,
        List<PublicGameEventDto>? existingEvents,
        int firstEventToPublish)
    {
        var events = existingEvents ?? record.Response.Events.ToList();
        var match = game.Match;
        var botActions = 0;
        while (!match.IsFinished
            && game.Players[match.ToMove.Index()] is { } bot
            && botActions < MaximumAutomaticActionsPerRequest)
        {
            botActions++;
            var botSeat = match.ToMove;
            var botBefore = match.GetView(botSeat);
            BelotAction botAction;
            try
            {
                botAction = bot.Decide(botBefore);
            }
            catch (Exception exception)
            {
                this.logger.LogError(
                    exception,
                    "Automatic multiplayer player {Seat} failed for game {GameId}; the accepted human action remains committed at revision {Revision}.",
                    botSeat,
                    game.GameId,
                    game.Revision);
                record.AutomationPending = true;
                await this.PublishEventsSafelyAsync(game.GameId, game.Revision, events, firstEventToPublish);
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Unavailable,
                    CurrentRevision: game.Revision,
                    Error: "The human action was accepted, but an automatic player could not decide. Retry the same idempotency key to continue.");
            }

            var botResult = match.Act(botSeat, botAction);
            if (botResult != BelotActResult.Ok)
            {
                this.logger.LogError(
                    "Automatic multiplayer player {Seat} returned an action rejected as {Result} for game {GameId} at revision {Revision}.",
                    botSeat,
                    botResult,
                    game.GameId,
                    game.Revision);
                record.AutomationPending = true;
                await this.PublishEventsSafelyAsync(game.GameId, game.Revision, events, firstEventToPublish);
                return new MultiplayerGameServiceResult(
                    MultiplayerGameServiceStatus.Unavailable,
                    CurrentRevision: game.Revision,
                    Error: "The human action was accepted, but an automatic player's action was rejected. Retry the same idempotency key to continue.");
            }

            if (match.IsFinished)
            {
                game.MarkCompleted();
            }

            var botAfter = match.GetView(botSeat);
            events.AddRange(GameEventProjector.Project(
                botBefore,
                botAfter,
                botSeat,
                botAction,
                events.Count,
                actorIsAutomatic: true));
            record.Response = CreateActionResponse(game, submittingSeat, events);
            record.AutomationPending = !match.IsFinished
                && game.Players[match.ToMove.Index()] is not null;
        }

        record.AutomationPending = false;
        if (match.IsFinished)
        {
            game.MarkCompleted();
            await this.TryReleaseCompletionAsync(game);
        }

        record.Response = CreateActionResponse(game, submittingSeat, events);
        record.AutomationPending = !match.IsFinished
            && game.Players[match.ToMove.Index()] is not null;
        await this.PublishEventsSafelyAsync(game.GameId, game.Revision, events, firstEventToPublish);
        if (record.AutomationPending)
        {
            return new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Unavailable,
                CurrentRevision: game.Revision,
                Error: "Automatic moves exceeded the per-request limit. Retry the same idempotency key or ask another room member to resume.");
        }

        return new MultiplayerGameServiceResult(
            MultiplayerGameServiceStatus.Success,
            ActionResponse: record.Response);
    }

    private async Task TryReleaseCompletionAsync(ActiveMultiplayerGame game)
    {
        if (!game.Match.IsFinished || game.Match.IsStopped || !game.CompletionReleasePending)
        {
            return;
        }

        try
        {
            var status = await this.coordinatedCompletion().CompleteAsync(game, CancellationToken.None);
            if (status == PrestartRoomStatus.Success)
            {
                game.MarkCompletionReleased();
            }
            else
            {
                this.logger.LogError("Completed multiplayer reservation release failed with status {Status} for game {GameId}.", status, game.GameId);
            }
        }
        catch (LobbyInvitationStorageException exception)
        {
            this.logger.LogError(exception, "Completed multiplayer reservation release failed for game {GameId}; it will be retried.", game.GameId);
        }
        catch (LobbyInvitationConfigurationException exception)
        {
            this.logger.LogError(exception, "Completed multiplayer reservation release is not configured for game {GameId}; it will be retried.", game.GameId);
        }
    }

    private async Task PublishEventsSafelyAsync(
        string gameId,
        long revision,
        IReadOnlyList<PublicGameEventDto> events,
        int firstEventIndex)
    {
        if (firstEventIndex >= events.Count)
        {
            return;
        }

        try
        {
            await this.realtime.PublishGameEventsAsync(
                gameId,
                revision,
                events.Skip(firstEventIndex).ToArray(),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            this.logger.LogWarning(
                exception,
                "Could not publish public multiplayer events for game {GameId} revision {Revision}.",
                gameId,
                revision);
        }
    }

    private static MultiplayerGameActionResponse CreateActionResponse(
        ActiveMultiplayerGame game,
        PlayerPosition submittingSeat,
        IReadOnlyList<PublicGameEventDto> events) =>
        new(
            game.Revision,
            submittingSeat,
            ApiMapper.ToState(game.GameId, game.Bots, game.Match.GetView(submittingSeat)),
            events.ToArray());

    private async Task<MemberRoomAccess> GetMemberRoomAsync(
        ClaimsPrincipal caller,
        string gameId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(caller, out var userId))
        {
            return new MemberRoomAccess(null, null, null, new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Unauthorized));
        }

        var room = await this.rooms.FindAsync(gameId, cancellationToken);
        if (room is null)
        {
            return new MemberRoomAccess(userId, null, null, new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.NotFound));
        }

        var membership = await this.rooms.FindMembershipAsync(gameId, userId, cancellationToken);
        return membership is null
            ? new MemberRoomAccess(userId, room, null, new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Forbidden))
            : new MemberRoomAccess(userId, room, membership, null);
    }

    private static ActiveMultiplayerGame CreateGame(MultiplayerRoom room)
    {
        var players = new IPlayer?[4];
        var humanSeats = PlayerPosition.Unknown;
        var bots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seat in room.Seats)
        {
            if (seat.OwnerUserId is not null)
            {
                if (seat.BotProfileId is not null)
                {
                    throw new InvalidOperationException($"Human seat {seat.Position} also has a bot profile.");
                }

                humanSeats |= seat.Position;
                continue;
            }

            var botProfile = seat.BotProfileId
                ?? throw new InvalidOperationException($"Seat {seat.Position} is neither human-owned nor assigned a bot.");
            bots.Add(seat.Position.ToString(), botProfile);
            players[seat.Position.Index()] = BotProfiles.Create(botProfile);
        }

        var match = new BelotMatch(options: new BelotMatchOptions
        {
            FirstToPlay = PlayerPosition.South,
            RecordHistory = true,
            HumanSeats = humanSeats,
        });
        match.Start();
        return new ActiveMultiplayerGame(room.RoomId, room, match, bots, players);
    }

    private static MultiplayerGameServiceResult MapRepositoryResult(MultiplayerRoomRepositoryResult result) =>
        result.Status switch
        {
            MultiplayerRoomRepositoryStatus.Success => new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Success,
                result.Room),
            MultiplayerRoomRepositoryStatus.NotFound => new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.NotFound),
            MultiplayerRoomRepositoryStatus.NotMember or MultiplayerRoomRepositoryStatus.NotHost =>
                new MultiplayerGameServiceResult(MultiplayerGameServiceStatus.Forbidden),
            MultiplayerRoomRepositoryStatus.NotEnoughPlayers => new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "At least two human players must join before starting."),
            MultiplayerRoomRepositoryStatus.MembersNotReady => new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "Every joined human player must be ready before starting."),
            MultiplayerRoomRepositoryStatus.LobbyClosed => new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: "The lobby is no longer waiting for a start."),
            _ => new MultiplayerGameServiceResult(
                MultiplayerGameServiceStatus.Conflict,
                Error: $"The lobby cannot start: {result.Status}."),
        };

    private static bool TryGetUserId(ClaimsPrincipal caller, out string userId)
    {
        userId = caller.FindFirst("sub")?.Value ?? string.Empty;
        return caller.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(userId);
    }

    private sealed record MemberRoomAccess(
        string? UserId,
        MultiplayerRoom? Room,
        RoomMembership? Membership,
        MultiplayerGameServiceResult? Result);
}
