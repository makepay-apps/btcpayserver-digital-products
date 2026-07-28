#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class PostgresStartupMigrationIntegrationTests
{
    [Fact]
    public async Task Normal_btcpay_startup_creates_and_records_the_plugin_schema_migration()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("MAKEPAY_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(baseConnectionString)) return;

        var databaseName = $"makepay_startup_{Guid.NewGuid():N}";
        var workspace = Path.Combine(
            Path.GetTempPath(),
            $"makepay-digital-products-startup-{Guid.NewGuid():N}");
        var dataDirectory = Path.Combine(workspace, "data");
        var pluginDirectory = Path.Combine(workspace, "plugins");
        var pluginIdentifier = new DigitalProductsPlugin().Identifier;
        var installedPluginDirectory = Path.Combine(pluginDirectory, pluginIdentifier);
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(installedPluginDirectory);
        File.Copy(
            typeof(DigitalProductsPlugin).Assembly.Location,
            Path.Combine(installedPluginDirectory, $"{pluginIdentifier}.dll"));

        var databaseConnectionString = await CreateDatabase(baseConnectionString, databaseName);
        IWebHost? host = null;
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["network"] = "regtest",
                    ["chains"] = "",
                    ["nodefaultchain"] = "true",
                    ["postgres"] = databaseConnectionString,
                    ["datadir"] = dataDirectory,
                    ["plugindir"] = pluginDirectory,
                    ["TEST_RUNNER_ENABLED"] = "true",
                    ["disable-registration"] = "true",
                    ["updateurl"] = ""
                })
                .Build();
            var repositoryRoot = FindRepositoryRoot();
            var contentRoot = Path.Combine(repositoryRoot, "submodules", "btcpayserver", "BTCPayServer");

            host = new WebHostBuilder()
                .UseDefaultServiceProvider(options => options.ValidateScopes = true)
                .UseEnvironment(Environments.Development)
                .UseConfiguration(configuration)
                .UseContentRoot(contentRoot)
                .UseWebRoot(Path.Combine(contentRoot, "wwwroot"))
                .UseUrls("http://127.0.0.1:0")
                .UseKestrel()
                .UseStartup<Startup>()
                .Build();

            Assert.Contains(
                host.Services.GetServices<IBTCPayServerPlugin>(),
                plugin => plugin.Identifier == pluginIdentifier);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await host.StartWithTasksAsync(timeout.Token);

            await using var connection = new NpgsqlConnection(databaseConnectionString);
            await connection.OpenAsync(timeout.Token);
            await using var tableCommand = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM information_schema.tables
                    WHERE table_schema = @schema
                      AND table_name = 'Records'
                );
                """,
                connection);
            tableCommand.Parameters.AddWithValue("schema", DigitalProductsDbContext.Schema);
            Assert.True((bool)(await tableCommand.ExecuteScalarAsync(timeout.Token))!);

            await using var historyCommand = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM "__EFMigrationsHistory"
                    WHERE "MigrationId" = @migration_id
                );
                """,
                connection);
            historyCommand.Parameters.AddWithValue(
                "migration_id",
                "20260725000000_makepay_digital_records");
            Assert.True((bool)(await historyCommand.ExecuteScalarAsync(timeout.Token))!);
        }
        finally
        {
            host?.Dispose();
            NpgsqlConnection.ClearAllPools();
            await DropDatabase(baseConnectionString, databaseName);
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
        }
    }

    private static async Task<string> CreateDatabase(string baseConnectionString, string databaseName)
    {
        var admin = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"CREATE DATABASE {QuoteIdentifier(databaseName)};",
            connection);
        await command.ExecuteNonQueryAsync();

        var database = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = databaseName,
            Pooling = false
        };
        return database.ConnectionString;
    }

    private static async Task DropDatabase(string baseConnectionString, string databaseName)
    {
        var admin = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using (var terminate = new NpgsqlCommand(
                         """
                         SELECT pg_terminate_backend(pid)
                         FROM pg_stat_activity
                         WHERE datname = @database
                           AND pid <> pg_backend_pid();
                         """,
                         connection))
        {
            terminate.Parameters.AddWithValue("database", databaseName);
            await terminate.ExecuteNonQueryAsync();
        }

        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS {QuoteIdentifier(databaseName)};",
            connection);
        await drop.ExecuteNonQueryAsync();
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".gitmodules")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the plugin repository root.");
    }

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
