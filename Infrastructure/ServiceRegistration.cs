using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Configuration;
using UNVToUNXMigration.Services;

namespace UNVToUNXMigration.Infrastructure;

/// <summary>
/// Registers everything a migration run needs. Shared by the console
/// application and the web front end, so both run exactly the same code.
/// Register a different ILogger after this call to replace the console logger.
/// </summary>
public static class ServiceRegistration
{
    public static IServiceCollection AddMigrationServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Configuration
        services.Configure<SapBoConfiguration>(configuration.GetSection(SapBoConfiguration.SectionName));
        services.Configure<ApplicationConfiguration>(configuration.GetSection(ApplicationConfiguration.SectionName));

        // Infrastructure
        services.AddSingleton<ILogger, ConsoleLogger>();
        services.AddSingleton<LogonTokenStore>();
        services.AddHttpClient<IHttpClientWrapper, HttpClientWrapper>((serviceProvider, client) =>
        {
            var config = serviceProvider.GetRequiredService<IOptions<SapBoConfiguration>>().Value;
            var baseUrl = config.BaseUrl;

            if (!baseUrl.EndsWith("/"))
            {
                baseUrl += "/";
            }

            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(config.RequestTimeoutSeconds);
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = false,
            // No Credentials set (SocketsHttpHandler's equivalent of
            // HttpClientHandler.UseDefaultCredentials = false) - logon is
            // handled explicitly via the X-SAP-LogonToken header.
            // On a long run (hours), an intermediate device (firewall, load
            // balancer, SAP Web Dispatcher) can silently drop an idle/aged TCP
            // connection without the client noticing. Without a bound here the
            // pool holds onto such a connection forever and every request
            // routed onto it hangs until HttpClient.Timeout - which is exactly
            // what "everything times out after ~1.5 hours" looks like. Forcing
            // periodic recycling means a dead connection is replaced long
            // before it gets a chance to strand a request.
            PooledConnectionLifetime = TimeSpan.FromMinutes(4),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
        });

        // Services
        services.AddSingleton<MigrationProgress>();
        services.AddSingleton<IAuthenticationService, AuthenticationService>();
        services.AddSingleton<IDocumentService, DocumentService>(); // Injects Auth Service automatically
        services.AddSingleton<IExcelMappingService, ExcelMappingService>();
        services.AddSingleton<IMigrationService, MigrationService>();
        return services;
    }
}
