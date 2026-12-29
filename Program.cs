using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Configuration;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Services;

namespace UNVToUNXMigration;

class Program
{
    static async Task Main(string[] args)
    {
        // 1. Setup Configuration
        var builder = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);

        IConfiguration configuration = builder.Build();

        // 2. Setup Dependency Injection
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddMigrationServices(configuration);
        var serviceProvider = serviceCollection.BuildServiceProvider();

        // 3. Application Flow
        var logger = serviceProvider.GetRequiredService<ILogger>();
        logger.LogInformation("Starting UNV to UNX Data Source Migration Tool...");

        IAuthenticationService? authService = null;

        try
        {
            authService = serviceProvider.GetRequiredService<IAuthenticationService>();
            var migrationService = serviceProvider.GetRequiredService<IMigrationService>();
            var excelService = serviceProvider.GetRequiredService<IExcelMappingService>();
            var config = serviceProvider.GetRequiredService<IOptions<ApplicationConfiguration>>().Value;

            // Step 1: Read the mapping file (before logging on - nothing to do without it)
            string mappingFilePath = Path.Combine(config.OutputDirectory ?? AppDomain.CurrentDomain.BaseDirectory, config.MappingFileName);
            if (!File.Exists(mappingFilePath))
            {
                logger.LogError($"Migration aborted. The mapping Excel file was not found at: {mappingFilePath}");
                logger.LogWarning("Please create an Excel file with headers 'Source UNV ID' and 'Target UNX ID' containing your data source mappings.");
                return;
            }

            var loadedMappings = excelService.ReadMappings(mappingFilePath);
            if (loadedMappings.Count == 0)
            {
                logger.LogError("No mappings found in the Excel file.");
                return;
            }
            logger.LogInformation($"Loaded {loadedMappings.Count} mappings from Excel.");

            // Step 2: Authentication
            if (!await authService.LogonAsync())
            {
                logger.LogError("Authentication failed. Exiting application.");
                return;
            }

            // Step 3: Scan and convert, one document at a time
            await migrationService.RunAsync(loadedMappings);
        }
        catch (Exception ex)
        {
            logger.LogError("An unhandled exception occurred.", ex);
        }
        finally
        {
            if (authService != null)
            {
                await authService.LogoffAsync();
            }
            logger.LogInformation("Application finished. Press any key to exit.");
            Console.ReadKey();
        }
    }
}
