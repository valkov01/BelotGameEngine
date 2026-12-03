namespace Belot.WebApi.Tests;

using Belot.WebApi;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Npgsql;

using Xunit;

public sealed class LobbyInvitationDependencyInjectionTests
{
    private static readonly string EncodedKey = Convert.ToBase64String(
        Enumerable.Range(0, LobbyInvitationKeyRing.MinimumKeyBytes).Select(value => (byte)value).ToArray());

    [Fact]
    public async Task ApplicationStartsWithoutInvitationKeysAndRegistryFailsClosedWhenRequested()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/health");

        Assert.True(response.IsSuccessStatusCode);
        Assert.NotNull(factory.Services.GetRequiredService<IMultiplayerGameService>());
        var closure = factory.Services.GetRequiredService<Func<ICoordinatedMultiplayerClosure>>();
        Assert.Throws<LobbyInvitationConfigurationException>(() => closure());
        var completion = factory.Services.GetRequiredService<Func<ICoordinatedMultiplayerCompletion>>();
        Assert.Throws<LobbyInvitationConfigurationException>(() => completion());
        Assert.Throws<LobbyInvitationConfigurationException>(
            () => factory.Services.GetRequiredService<ILobbyInvitationRegistry>());
    }

    [Fact]
    public async Task RegistryIsAConfiguredSingletonAndUsesTheMultiplayerPersistenceSelection()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Multiplayer:PostgresConnectionString"] =
                "Host=localhost;Database=belot_test_di;Username=belot;Password=unused",
        });
        var existingDataSource = NpgsqlDataSource.Create(
            "Host=localhost;Database=belot_test_di;Username=belot;Password=unused");
        var services = new ServiceCollection();
        services.AddSingleton(existingDataSource);
        services.AddLobbyInvitationRegistry(configuration);

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ILobbyInvitationRegistry>();

        Assert.IsType<PostgresLobbyInvitationRegistry>(registry);
        Assert.Same(registry, provider.GetRequiredService<ILobbyInvitationRegistry>());
        Assert.Same(existingDataSource, provider.GetRequiredService<NpgsqlDataSource>());
        Assert.Single(provider.GetServices<NpgsqlDataSource>());
    }

    [Fact]
    public async Task InMemoryRegistryIsSelectedWithoutMultiplayerPersistenceConfiguration()
    {
        var services = new ServiceCollection();
        services.AddLobbyInvitationRegistry(CreateConfiguration(new Dictionary<string, string?>()));

        await using var provider = services.BuildServiceProvider();

        Assert.IsType<InMemoryLobbyInvitationRegistry>(provider.GetRequiredService<ILobbyInvitationRegistry>());
        Assert.Empty(provider.GetServices<NpgsqlDataSource>());
    }

    [Fact]
    public async Task InvalidInvitationConfigurationFailsValidationWhenRegistryIsRequested()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["LobbyInvitations:CurrentKeyId"] = "primary",
            ["LobbyInvitations:Keys:primary"] = "not-a-valid-key",
        });
        var services = new ServiceCollection();
        services.AddLobbyInvitationRegistry(configuration);

        await using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<ILobbyInvitationRegistry>());
        Assert.DoesNotContain("not-a-valid-key", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TeamMatchMaintenanceRejectsInvalidBounds()
    {
        using var factory = new ApiFactory()
            .WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration(
                    (_, configuration) =>
                        configuration.AddInMemoryCollection(
                            new Dictionary<string, string?>
                            {
                                ["TeamMatch:Maintenance:BatchSize"] = "0",
                            })));

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }

    private static IConfiguration CreateConfiguration(IReadOnlyDictionary<string, string?> extraValues)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["LobbyInvitations:CurrentKeyId"] = "primary",
            ["LobbyInvitations:Keys:primary"] = EncodedKey,
        };
        foreach (var pair in extraValues)
        {
            values[pair.Key] = pair.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
