namespace Belot.WebApi.Tests;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;
using Xunit.Abstractions;

public sealed class TeamMatchV2AutomatedGameplayTests
{
    private const string InvitationKey =
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private readonly ITestOutputHelper output;

    public TeamMatchV2AutomatedGameplayTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Theory]
    [Trait("Category", "TeamMatchV2E2E")]
    [MemberData(
        nameof(TeamMatchSimulationScenario.V2Gameplay),
        MemberType = typeof(TeamMatchSimulationScenario))]
    public async Task HttpGameplayCoversSupportedV2RosterShapesAndBarometerModes(
        TeamMatchSimulationScenario scenario)
    {
        var audit = await this.RunAsync(scenario);

        Assert.Equal(4, audit.Scenario.ScheduledDeals);
        Assert.True(audit.ActualDeals >= audit.Scenario.ScheduledDeals);
    }

    [Theory]
    [Trait("Category", "TeamMatchV2Matrix")]
    [Trait("Category", "TeamMatchV2Boundary")]
    [MemberData(
        nameof(TeamMatchSimulationScenario.V2Boundary),
        MemberType = typeof(TeamMatchSimulationScenario))]
    public async Task HttpGameplayCoversEveryV2BoundaryConfiguration(
        TeamMatchSimulationScenario scenario)
    {
        var audit = await this.RunAsync(scenario);

        Assert.Contains(scenario.ScheduledDeals, new[] { 4, 20 });
        Assert.True(audit.ActualDeals >= scenario.ScheduledDeals);
    }

    [Theory]
    [Trait("Category", "TeamMatchV2Matrix")]
    [MemberData(
        nameof(TeamMatchSimulationScenario.V2Interior),
        MemberType = typeof(TeamMatchSimulationScenario))]
    public async Task HttpGameplayCoversEveryV2InteriorConfiguration(
        TeamMatchSimulationScenario scenario)
    {
        var audit = await this.RunAsync(scenario);

        Assert.InRange(scenario.ScheduledDeals, 5, 19);
        Assert.True(audit.ActualDeals >= scenario.ScheduledDeals);
    }

    [Fact]
    public void CoverageCatalogContainsSixDeterministicFourDealConfigurations()
    {
        var scenarios = TeamMatchSimulationScenario.V2Gameplay
            .Select(row =>
                Assert.IsType<TeamMatchSimulationScenario>(Assert.Single(row)))
            .ToArray();

        Assert.Equal(6, scenarios.Length);
        Assert.All(
            new[] { 1, 2, 8 },
            humans => Assert.Equal(
                2,
                scenarios.Count(scenario => scenario.HumanCount == humans)));
        Assert.All(scenarios, scenario =>
        {
            Assert.Equal(4, scenario.ScheduledDeals);
            Assert.Equal(10_620, scenario.Seed);
        });
        Assert.Equal(
            6,
            scenarios.Select(scenario =>
                    (scenario.HumanCount, scenario.BarometerEnabled))
                .Distinct()
                .Count());
    }

    [Fact]
    public void CoverageCatalogContainsOneHundredThirtySixUniqueV2Configurations()
    {
        var scenarios = TeamMatchSimulationScenario.V2Boundary
            .Concat(TeamMatchSimulationScenario.V2Interior)
            .Select(row =>
                Assert.IsType<TeamMatchSimulationScenario>(Assert.Single(row)))
            .ToArray();

        Assert.Equal(136, scenarios.Length);
        Assert.Equal(
            136,
            scenarios.Select(scenario =>
                    (scenario.HumanCount, scenario.ScheduledDeals))
                .Distinct()
                .Count());
        Assert.Equal(
            8,
            scenarios.Select(scenario => scenario.HumanCount).Distinct().Count());
        Assert.Equal(
            17,
            scenarios.Select(scenario => scenario.ScheduledDeals)
                .Distinct()
                .Count());
        Assert.All(scenarios, scenario =>
        {
            Assert.InRange(scenario.HumanCount, 1, 8);
            Assert.InRange(scenario.ScheduledDeals, 4, 20);
            Assert.Equal(10_620, scenario.Seed);
            Assert.Equal(
                scenario.HumanCount,
                scenario.HumanSeats().Distinct().Count());
        });
    }

    private async Task<TeamMatchSimulationAudit> RunAsync(
        TeamMatchSimulationScenario scenario)
    {
        using var root = new ApiFactory(
            teamMatchDeckSeed: scenario.Seed);
        using var factory = ConfigureV2(root);
        using var client = factory.CreateClient();
        var simulator = new TeamMatchHttpSimulator(
            client,
            this.output,
            matchId => factory.Services
                .GetRequiredService<TeamMatchLobbyService>()
                .GetCoordinatorForAudit(matchId));
        return await simulator.RunV2Async(scenario);
    }

    private static WebApplicationFactory<Program> ConfigureV2(ApiFactory root) =>
        root.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TeamMatch:V2:Enabled"] = "true",
                        ["TeamMatch:Maintenance:Enabled"] = "true",
                        ["TeamMatch:Maintenance:Interval"] = "01:00:00",
                        ["TeamMatch:V2:IngressIpPerMinute"] = "10000",
                        ["TeamMatch:V2:IngressIpPerHour"] = "100000",
                        ["TeamMatch:V2:GameplayReadUserPerMinute"] = "10000",
                        ["TeamMatch:V2:GameplayReadUserPerHour"] = "10000",
                        ["TeamMatch:V2:GameplayActionUserPerMinute"] = "10000",
                        ["TeamMatch:V2:GameplayActionUserPerHour"] = "10000",
                        ["LobbyInvitations:CurrentKeyId"] = "test",
                        ["LobbyInvitations:Keys:test"] = InvitationKey,
                        ["Multiplayer:V2:CreationUserPerMinute"] = "10000",
                        ["Multiplayer:V2:CreationUserPerHour"] = "10000",
                        ["Multiplayer:V2:CreationIpPerMinute"] = "10000",
                        ["Multiplayer:V2:CreationIpPerHour"] = "10000",
                        ["Multiplayer:V2:RedemptionUserPerMinute"] = "10000",
                        ["Multiplayer:V2:RedemptionUserPerHour"] = "10000",
                        ["Multiplayer:V2:RedemptionIpPerMinute"] = "10000",
                        ["Multiplayer:V2:RedemptionIpPerHour"] = "10000",
                        ["Multiplayer:V2:MutationUserPerMinute"] = "10000",
                        ["Multiplayer:V2:MutationUserPerHour"] = "10000",
                        ["Multiplayer:V2:MutationIpPerMinute"] = "10000",
                        ["Multiplayer:V2:MutationIpPerHour"] = "10000",
                    })));
}
