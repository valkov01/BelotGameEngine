namespace Belot.WebApi;

using Microsoft.Extensions.Options;

internal sealed class MultiplayerMaintenanceOptions
{
    public const string SectionName = "Multiplayer:Maintenance";

    public bool Enabled { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);

    public int BatchSize { get; set; } = 32;
}

internal sealed class MultiplayerMaintenanceService(
    IOptions<MultiplayerMaintenanceOptions> options,
    TimeProvider timeProvider,
    MultiplayerGameStore games,
    Func<ICoordinatedMultiplayerClosure> closure,
    Func<ICoordinatedMultiplayerCompletion> completion,
    ILogger<MultiplayerMaintenanceService> logger) : BackgroundService
{
    private readonly SemaphoreSlim cycleGate = new(1, 1);
    private string? lastGameId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await this.RunOnceAsync(stoppingToken);
            await Task.Delay(options.Value.Interval, timeProvider, stoppingToken);
        }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        await this.cycleGate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                await closure().ExpireAsync(options.Value.BatchSize, cancellationToken);
            }
            catch (LobbyInvitationStorageException exception)
            {
                logger.LogError(exception, "Waiting multiplayer lobby expiration failed; it will be retried.");
            }
            catch (LobbyInvitationConfigurationException exception)
            {
                logger.LogError(exception, "Waiting multiplayer lobby expiration is not configured; it will be retried.");
            }

            var candidates = games.PendingCompletionBatch(this.lastGameId, options.Value.BatchSize);
            foreach (var game in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.lastGameId = game.GameId;
                if (!await game.Gate.WaitAsync(0, cancellationToken))
                {
                    continue;
                }

                try
                {
                    if (!game.CompletionReleasePending || !game.Match.IsFinished || game.Match.IsStopped
                        || !ReferenceEquals(games.Find(game.GameId), game))
                    {
                        continue;
                    }

                    try
                    {
                        var status = await completion().CompleteAsync(game, cancellationToken);
                        if (status == PrestartRoomStatus.Success)
                        {
                            game.MarkCompletionReleased();
                        }
                        else
                        {
                            logger.LogError("Completed multiplayer reservation release failed with status {Status} for game {GameId}.", status, game.GameId);
                        }
                    }
                    catch (LobbyInvitationStorageException exception)
                    {
                        logger.LogError(exception, "Completed multiplayer reservation release failed for game {GameId}; it will be retried.", game.GameId);
                    }
                    catch (LobbyInvitationConfigurationException exception)
                    {
                        logger.LogError(exception, "Completed multiplayer reservation release is not configured for game {GameId}; it will be retried.", game.GameId);
                    }
                }
                finally
                {
                    game.Gate.Release();
                }
            }
        }
        finally
        {
            this.cycleGate.Release();
        }
    }
}
