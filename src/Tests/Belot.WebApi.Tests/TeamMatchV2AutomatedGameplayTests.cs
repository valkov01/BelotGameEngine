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

        var audit = await simulator.RunV2Async(scenario);

        Assert.Equal(4, audit.Scenario.ScheduledDeals);
        Assert.True(audit.ActualDeals >= audit.Scenario.ScheduledDeals);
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

    private static WebApplicationFactory<Program> ConfigureV2(ApiFactory root) =>
        root.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TeamMatch:V2:Enabled"] = "true",
                        ["TeamMatch:Maintenance:Enabled"] = "true",
                        ["TeamMatch:Maintenance:Interval"] = "01:00:00",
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
