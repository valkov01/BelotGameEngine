namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

public sealed class TeamMatchMaintenanceTests
{
    [Fact]
    public async Task DisabledMaintenanceDoesNotResolveRegistry()
    {
        var fixture = new Fixture(false);
        var resolves = 0;
        var service = fixture.CreateService(() =>
        {
            Interlocked.Increment(ref resolves);
            throw new InvalidOperationException();
        });

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(0, resolves);
    }

    [Fact]
    public async Task EnabledMaintenanceExpiresWaitingAndReleasesReservation()
    {
        var fixture = new Fixture(true);
        var created = await fixture.CreateAsync("host");
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);

        await fixture.CreateService().RunOnceAsync(
            CancellationToken.None);

        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            fixture.Rooms.GetLifecycleStateSnapshotForAudit(
                created.Lobby!.MatchId));
        Assert.Null(await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
    }

    [Fact]
    public async Task ScanBatchesAreBoundedAndCursorFair()
    {
        var fixture = new Fixture(true, batchSize: 2);
        var created = await Task.WhenAll(
            fixture.CreateAsync("a"),
            fixture.CreateAsync("b"),
            fixture.CreateAsync("c"));
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);

        await fixture.CreateService().RunOnceAsync(
            CancellationToken.None);
        var first = created.Count(item =>
            fixture.Rooms.GetLifecycleStateSnapshotForAudit(
                item.Lobby!.MatchId)
            == TeamMatchLobbyLifecycleState.Expired);
        await fixture.CreateService().RunOnceAsync(
            CancellationToken.None);
        var second = created.Count(item =>
            fixture.Rooms.GetLifecycleStateForAudit(
                item.Lobby!.MatchId)
            == TeamMatchLobbyLifecycleState.Expired);

        Assert.Equal(2, first);
        Assert.Equal(3, second);
    }

    [Fact]
    public async Task ConcurrentCyclesDoNotOverlap()
    {
        var fixture = new Fixture(true);
        var service = fixture.CreateService();
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.BeforeCycleForAudit = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var first = service.RunOnceAsync(CancellationToken.None);
        await entered.Task;
        var second = service.RunOnceAsync(CancellationToken.None);
        release.TrySetResult();

        await Task.WhenAll(first, second);
        Assert.Equal(
            1,
            service.CyclesStartedForAudit);
    }

    [Fact]
    public async Task StartedAndActivelyResolvingRoomsAreSkipped()
    {
        var fixture = new Fixture(true);
        var created = await fixture.CreateReadyAsync("host");
        var lease = fixture.Rooms.BeginStart(
            created.Lobby!.MatchId,
            "host").Lease!;
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);

        await fixture.CreateService().RunOnceAsync(
            CancellationToken.None);

        Assert.Equal(
            TeamMatchLobbyLifecycleState.Starting,
            fixture.Rooms.GetLifecycleStateForAudit(
                created.Lobby.MatchId));
        Assert.True(fixture.Rooms.RollbackStart(lease));
    }

    [Fact]
    public async Task MaintenanceReconcilesOnlyExistingStartAndRotationAttempts()
    {
        var fixture = new Fixture(true);
        var startCreated = await fixture.CreateReadyAsync("start-host");
        var start = fixture.Rooms.BeginStart(
            startCreated.Lobby!.MatchId,
            "start-host").Lease!;
        Assert.NotNull(fixture.Rooms.ConstructStart(start));
        await fixture.Registry.CloseAdmissionAsync(
            LobbyInvitationMode.TeamMatch,
            startCreated.Lobby.MatchId);
        Assert.True(fixture.Rooms.MarkStartUnresolved(start));

        var rotationCreated = await fixture.CreateAsync("rotation-host");
        var rotation = fixture.Rooms.BeginRegistryManagedV2Rotation(
            rotationCreated.Lobby!.MatchId,
            "rotation-host").Lease!;
        var rotated = await fixture.Registry.RotateAsync(
            TeamMatchInvitationPolicy.RotationRequest(
                rotation,
                fixture.Clock)!);
        Assert.True(rotated.IsIssued);
        Assert.True(fixture.Rooms.PublishRegistryManagedV2RotationCandidate(
            rotation,
            rotated.Invitation!.InvitationId));
        Assert.True(fixture.Rooms.MarkRegistryManagedV2RotationUnresolved(
            rotation));

        var service = fixture.CreateService();
        await service.RunOnceAsync(CancellationToken.None);

        Assert.NotNull(fixture.Rooms.GetCoordinatorForAudit(
            startCreated.Lobby.MatchId));
        Assert.Equal(
            rotated.Invitation.InvitationId,
            (await fixture.Registry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                rotationCreated.Lobby.MatchId))!.InvitationId);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();
        private readonly TeamMatchMaintenanceOptions options;

        public Fixture(bool enabled, int batchSize = 16)
        {
            this.options = new TeamMatchMaintenanceOptions
            {
                Enabled = enabled,
                Interval = TimeSpan.FromMinutes(1),
                BatchSize = batchSize,
            };
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)21, 32).ToArray()),
                    },
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SequenceRandom());
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4),
                timeProvider: this.clock);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
            this.Lifecycle =
                new TeamMatchCoordinatedLifecycleService(
                    this.Registry,
                    this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedLifecycleService Lifecycle { get; }

        public DateTimeOffset Clock => this.clock.GetUtcNow();

        public TeamMatchMaintenanceService CreateService(
            Func<ILobbyInvitationRegistry>? registry = null) =>
            new(
                Options.Create(this.options),
                this.clock,
                this.Rooms,
                () => this.Lifecycle,
                registry ?? (() => this.Registry),
                NullLogger<TeamMatchMaintenanceService>.Instance);

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public async Task<TeamMatchCreationResult> CreateReadyAsync(
            string host)
        {
            var created = await this.CreateAsync(host);
            for (var table = 1; table <= 2; table++)
            {
                foreach (var seat in new[]
                         {
                             Belot.Engine.Players.PlayerPosition.South,
                             Belot.Engine.Players.PlayerPosition.East,
                             Belot.Engine.Players.PlayerPosition.North,
                             Belot.Engine.Players.PlayerPosition.West,
                         })
                {
                    if (table == 1
                        && seat == Belot.Engine.Players.PlayerPosition.South)
                    {
                        continue;
                    }

                    Assert.Equal(
                        TeamMatchLobbyStatus.Success,
                        this.Rooms.SetBot(
                            created.Lobby!.MatchId,
                            host,
                            new SetTeamMatchBotRequest(
                                table,
                                seat,
                                "random")).Status);
                }
            }

            return created;
        }

        public void Advance(TimeSpan duration) =>
            this.clock.Advance(duration);
    }

    private sealed class SequenceRandom : ILobbyInvitationRandom
    {
        private int fill;

        public int NextInt32(int exclusiveMax) =>
            Interlocked.Increment(ref this.fill) % exclusiveMax;

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(
                buffer,
                Interlocked.Increment(ref this.fill));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(
            2026,
            12,
            5,
            18,
            0,
            0,
            TimeSpan.Zero).Ticks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref this.ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref this.ticks, duration.Ticks);
    }
}
