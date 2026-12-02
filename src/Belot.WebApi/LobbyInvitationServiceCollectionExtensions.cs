namespace Belot.WebApi;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Npgsql;

internal static class LobbyInvitationServiceCollectionExtensions
{
    public static IServiceCollection AddLobbyInvitationRegistry(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<LobbyInvitationOptions>, LobbyInvitationOptionsValidator>();
        services.AddOptions<LobbyInvitationOptions>()
            .Bind(configuration.GetSection(LobbyInvitationOptions.SectionName))
            .ValidateOnStart();

        var postgresConnectionString = configuration.GetConnectionString("Multiplayer")
            ?? configuration["Multiplayer:PostgresConnectionString"];
        if (!string.IsNullOrWhiteSpace(postgresConnectionString))
        {
            services.TryAddSingleton(_ => NpgsqlDataSource.Create(postgresConnectionString));
        }

        services.TryAddSingleton<ILobbyInvitationRandom, SecureLobbyInvitationRandom>();
        services.AddSingleton<ILobbyInvitationRegistry>(provider =>
        {
            var settings = LobbyInvitationSettings.Create(
                provider.GetRequiredService<IOptions<LobbyInvitationOptions>>().Value);
            var utcNow = provider.GetRequiredService<TimeProvider>().GetUtcNow;
            var random = provider.GetRequiredService<ILobbyInvitationRandom>();
            return string.IsNullOrWhiteSpace(postgresConnectionString)
                ? new InMemoryLobbyInvitationRegistry(settings, utcNow, random)
                : new PostgresLobbyInvitationRegistry(
                    provider.GetRequiredService<NpgsqlDataSource>(),
                    settings,
                    utcNow,
                    random,
                    logger: provider.GetRequiredService<ILogger<PostgresLobbyInvitationRegistry>>());
        });

        return services;
    }
}
