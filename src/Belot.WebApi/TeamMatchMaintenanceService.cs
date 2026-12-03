namespace Belot.WebApi;

using Microsoft.Extensions.Options;

internal sealed class TeamMatchMaintenanceOptions
{
    public const string SectionName = "TeamMatch:Maintenance";

    public bool Enabled { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    public int BatchSize { get; set; } = 16;
}

internal sealed class TeamMatchMaintenanceService(
    IOptions<TeamMatchMaintenanceOptions> options,
    TimeProvider timeProvider,
    TeamMatchLobbyService rooms,
    Func<TeamMatchCoordinatedLifecycleService> lifecycle,
    Func<ILobbyInvitationRegistry> invitations,
    ILogger<TeamMatchMaintenanceService> logger) : BackgroundService
{
    private readonly SemaphoreSlim cycleGate = new(1, 1);
    private string? afterExpiration;
    private string? afterCompletion;
    private string? afterRelease;
    private string? afterStart;
    private string? afterRotation;
    private Guid? afterCompensation;
    private int cyclesStarted;

    internal int CyclesStartedForAudit => Volatile.Read(
        ref this.cyclesStarted);

    internal Func<Task>? BeforeCycleForAudit { get; set; }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await this.RunOnceAsync(stoppingToken);
            await Task.Delay(
                options.Value.Interval,
                timeProvider,
                stoppingToken);
        }
    }

    internal async Task RunOnceAsync(
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled
            || !await this.cycleGate.WaitAsync(
                0,
                cancellationToken))
        {
            return;
        }

        try
        {
            Interlocked.Increment(ref this.cyclesStarted);
            if (this.BeforeCycleForAudit is not null)
            {
                await this.BeforeCycleForAudit();
            }

            var batchSize = options.Value.BatchSize;
            await this.RunExpirationAsync(batchSize, cancellationToken);
            await this.RunCompletionAsync(batchSize, cancellationToken);
            await this.RunReleaseAsync(batchSize, cancellationToken);
            await this.RunStartRecoveryAsync(batchSize, cancellationToken);
            await this.RunRotationRecoveryAsync(batchSize, cancellationToken);
            await this.RunCompensationAsync(batchSize, cancellationToken);
        }
        finally
        {
            this.cycleGate.Release();
        }
    }

    private async Task RunExpirationAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var ids = rooms.ExpiringWaitingBatch(
            this.afterExpiration,
            batchSize);
        if (ids.Count == 0)
        {
            this.afterExpiration = null;
            return;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lifecycle().ExpireAsync(id, cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Team Match waiting expiration failed with {ExceptionType}.",
                    exception.GetType().Name);
            }
            finally
            {
                this.afterExpiration = id;
            }
        }
    }

    private async Task RunCompletionAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var ids = rooms.CompletedTeamMatchBatch(
            this.afterCompletion,
            batchSize);
        if (ids.Count == 0)
        {
            this.afterCompletion = null;
            return;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lifecycle().CompleteAsync(id, cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Team Match completion release failed with {ExceptionType}.",
                    exception.GetType().Name);
            }
            finally
            {
                this.afterCompletion = id;
            }
        }
    }

    private async Task RunReleaseAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var ids = rooms.TerminalReleaseBatch(
            this.afterRelease,
            batchSize);
        if (ids.Count == 0)
        {
            this.afterRelease = null;
            return;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lifecycle().RetryReleaseAsync(
                    id,
                    cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Team Match terminal release retry failed with {ExceptionType}.",
                    exception.GetType().Name);
            }
            finally
            {
                this.afterRelease = id;
            }
        }
    }

    private async Task RunStartRecoveryAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var ids = rooms.UnresolvedStartBatch(
            this.afterStart,
            batchSize);
        if (ids.Count == 0)
        {
            this.afterStart = null;
            return;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lifecycle().ReconcileStartAsync(
                    id,
                    cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Team Match start reconciliation failed with {ExceptionType}.",
                    exception.GetType().Name);
            }
            finally
            {
                this.afterStart = id;
            }
        }

        if (ids.Count < batchSize
            || rooms.UnresolvedStartBatch(
                this.afterStart,
                1).Count == 0)
        {
            this.afterStart = null;
        }
    }

    private async Task RunRotationRecoveryAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var ids = rooms.UnresolvedRotationBatch(
            this.afterRotation,
            batchSize);
        if (ids.Count == 0)
        {
            this.afterRotation = null;
            return;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await lifecycle().ReconcileRotationAsync(
                    id,
                    cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    "Team Match rotation reconciliation failed with {ExceptionType}.",
                    exception.GetType().Name);
            }
            finally
            {
                this.afterRotation = id;
            }
        }

        if (ids.Count < batchSize
            || rooms.UnresolvedRotationBatch(
                this.afterRotation,
                1).Count == 0)
        {
            this.afterRotation = null;
        }
    }

    private async Task RunCompensationAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        try
        {
            if (invitations()
                is not PostgresLobbyInvitationRegistry postgres)
            {
                return;
            }

            this.afterCompensation =
                await postgres.RetryPendingTeamMatchCompensationsAfterAsync(
                    this.afterCompensation,
                    batchSize,
                    cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException)
        {
            logger.LogError(
                "Team Match creation compensation retry failed with {ExceptionType}.",
                exception.GetType().Name);
        }
    }
}
