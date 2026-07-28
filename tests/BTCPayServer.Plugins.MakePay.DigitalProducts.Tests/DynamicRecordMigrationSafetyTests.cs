#nullable enable
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

[CollectionDefinition(Name)]
public sealed class DynamicRecordMigrationSafetyCollection
    : ICollectionFixture<DynamicRecordMigrationSafetyDatabase>
{
    public const string Name = "Dynamic record migration safety";
}

[Collection(DynamicRecordMigrationSafetyCollection.Name)]
public sealed class DynamicRecordMigrationSafetyTests(
    DynamicRecordMigrationSafetyDatabase database)
{
    [Fact]
    public async Task Reupgrade_imports_records_created_by_the_legacy_version()
    {
        if (!database.Available) return;

        var storeId = $"downgrade-{Guid.NewGuid():N}";
        var factory = database.CreateFactory();
        var records = new DigitalRecordStore(factory);
        IReadOnlyCollection<DigitalOrder> legacy =
        [
            Order("before-downgrade", DigitalOrderStatus.Paid, 1)
        ];
        var clearCount = 0;

        Task<IReadOnlyCollection<DigitalOrder>> LoadLegacy() =>
            Task.FromResult(legacy);

        Task ClearLegacy()
        {
            legacy = [];
            clearCount++;
            return Task.CompletedTask;
        }

        var firstVersion = new DynamicRecordMigrationService(factory, records);
        await EnsureOrders(firstVersion, storeId, LoadLegacy, ClearLegacy);
        Assert.Empty(legacy);
        Assert.NotNull(await records.Get<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            "before-downgrade"));

        // A pre-1.7 process starts from the cleared blob and creates a new
        // legacy record. A real re-upgrade starts a new process, so its
        // process-local completion cache is empty even though v1.7.0's
        // persistent completion setting remains in the database.
        legacy =
        [
            Order("created-during-downgrade", DigitalOrderStatus.Pending, 0)
        ];
        var upgradedVersion = new DynamicRecordMigrationService(factory, records);
        await EnsureOrders(upgradedVersion, storeId, LoadLegacy, ClearLegacy);

        Assert.Empty(legacy);
        Assert.Equal(2, clearCount);
        Assert.NotNull(await records.Get<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            "created-during-downgrade"));
        await using var db = factory.CreateDbContext();
        Assert.Equal(
            2,
            await db.Records.CountAsync(value =>
                value.StoreId == storeId &&
                value.Kind == DigitalRecordKind.DigitalOrder));
    }

    [Fact]
    public async Task Legacy_reconciliation_preserves_newer_rows_and_imports_new_ids()
    {
        if (!database.Available) return;

        var storeId = $"stale-{Guid.NewGuid():N}";
        var factory = database.CreateFactory();
        var records = new DigitalRecordStore(factory);
        var current = Order("same-id", DigitalOrderStatus.Paid, 9);
        current.DeliveryEmailQueued = true;
        await records.Save(
            storeId,
            DigitalRecordKind.DigitalOrder,
            current.Id,
            current,
            Metadata(current));

        long versionBefore;
        await using (var db = factory.CreateDbContext())
        {
            versionBefore = await db.Records
                .Where(value =>
                    value.StoreId == storeId &&
                    value.Kind == DigitalRecordKind.DigitalOrder &&
                    value.Id == current.Id)
                .Select(value => value.Version)
                .SingleAsync();
        }

        IReadOnlyCollection<DigitalOrder> legacy =
        [
            Order("same-id", DigitalOrderStatus.Pending, 0),
            Order("new-id", DigitalOrderStatus.Paid, 2)
        ];
        var loadCount = 0;
        var service = new DynamicRecordMigrationService(factory, records);
        await EnsureOrders(
            service,
            storeId,
            () =>
            {
                loadCount++;
                return Task.FromResult(legacy);
            },
            () =>
            {
                legacy = [];
                return Task.CompletedTask;
            });

        var preserved = await records.Get<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            "same-id");
        Assert.NotNull(preserved);
        Assert.Equal(DigitalOrderStatus.Paid, preserved.Status);
        Assert.Equal(9, preserved.DownloadCount);
        Assert.True(preserved.DeliveryEmailQueued);
        Assert.NotNull(await records.Get<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            "new-id"));

        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(
                versionBefore,
                await db.Records
                    .Where(value =>
                        value.StoreId == storeId &&
                        value.Kind == DigitalRecordKind.DigitalOrder &&
                        value.Id == current.Id)
                    .Select(value => value.Version)
                    .SingleAsync());
        }

        // The successful migration remains cached for the lifetime of this
        // service instance.
        await EnsureOrders(
            service,
            storeId,
            () =>
            {
                loadCount++;
                return Task.FromResult(legacy);
            },
            () => Task.CompletedTask);
        Assert.Equal(1, loadCount);
    }

    [Fact]
    public async Task Independent_nodes_serialize_legacy_snapshots()
    {
        if (!database.Available) return;

        var storeId = $"nodes-{Guid.NewGuid():N}";
        var factory = database.CreateFactory();
        var records = new DigitalRecordStore(factory);
        var firstNode = new DynamicRecordMigrationService(factory, records);
        var secondNode = new DynamicRecordMigrationService(factory, records);
        IReadOnlyCollection<DigitalOrder> legacy =
        [
            Order("shared-record", DigitalOrderStatus.Pending, 0)
        ];
        var firstEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var clearCount = 0;

        Task ClearLegacy()
        {
            legacy = [];
            Interlocked.Increment(ref clearCount);
            return Task.CompletedTask;
        }

        var firstTask = EnsureOrders(
            firstNode,
            storeId,
            async () =>
            {
                firstEntered.TrySetResult(true);
                await releaseFirst.Task;
                return legacy.ToList();
            },
            ClearLegacy);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var secondTask = Task.Run(async () =>
        {
            secondStarted.TrySetResult(true);
            await EnsureOrders(
                secondNode,
                storeId,
                () =>
                {
                    secondEntered.TrySetResult(true);
                    return Task.FromResult(legacy);
                },
                ClearLegacy);
        });
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var enteredBeforeRelease = ReferenceEquals(
            secondEntered.Task,
            await Task.WhenAny(secondEntered.Task, Task.Delay(TimeSpan.FromMilliseconds(500))));
        releaseFirst.TrySetResult(true);
        await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(enteredBeforeRelease);
        Assert.True(secondEntered.Task.IsCompleted);
        Assert.Equal(1, clearCount);
        Assert.Empty(legacy);
        Assert.NotNull(await records.Get<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            "shared-record"));
    }

    private static Task EnsureOrders(
        DynamicRecordMigrationService service,
        string storeId,
        Func<Task<IReadOnlyCollection<DigitalOrder>>> loadLegacy,
        Func<Task> clearLegacy) =>
        service.Ensure(
            storeId,
            DigitalRecordKind.DigitalOrder,
            loadLegacy,
            value => value.Id,
            Metadata,
            clearLegacy);

    private static DigitalOrder Order(
        string id,
        DigitalOrderStatus status,
        int downloadCount) =>
        new()
        {
            Id = id,
            StoreId = "legacy-store",
            ProductId = "guide",
            BuyerEmail = "buyer@example.com",
            Status = status,
            DownloadCount = downloadCount,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };

    private static DigitalRecordMetadata Metadata(DigitalOrder value) => new(
        value.CreatedAt,
        value.BuyerEmail,
        value.InvoiceId,
        ProductId: value.ProductId,
        Status: value.Status.ToString(),
        DisplayName: value.ProductId,
        NumericValue: value.DownloadCount,
        SearchText: $"{value.Id} {value.BuyerEmail} {value.ProductId}");
}

public sealed class DynamicRecordMigrationSafetyDatabase : IAsyncLifetime
{
    private string? _baseConnectionString;
    private string? _databaseName;
    private string? _connectionString;

    public bool Available => _connectionString is not null;

    public async Task InitializeAsync()
    {
        _baseConnectionString = Environment.GetEnvironmentVariable("MAKEPAY_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(_baseConnectionString)) return;

        _databaseName = $"makepay_migration_safety_{Guid.NewGuid():N}";
        _connectionString = await CreateDatabase(
            _baseConnectionString,
            _databaseName);
        var factory = CreateFactory();
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(DigitalRecordsSchema.CreateSql);
    }

    public async Task DisposeAsync()
    {
        if (_baseConnectionString is null || _databaseName is null) return;
        await DropDatabase(_baseConnectionString, _databaseName);
    }

    public IDbContextFactory<DigitalProductsDbContext> CreateFactory()
    {
        if (_connectionString is null)
            throw new InvalidOperationException("The PostgreSQL test database is not available.");

        var options = new DbContextOptionsBuilder<DigitalProductsDbContext>()
            .UseNpgsql(
                _connectionString,
                npgsql => npgsql.EnableRetryOnFailure(3))
            .Options;
        return new MigrationSafetyContextFactory(options);
    }

    private static async Task<string> CreateDatabase(
        string baseConnectionString,
        string databaseName)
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

        return new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = databaseName,
            Pooling = false
        }.ConnectionString;
    }

    private static async Task DropDatabase(
        string baseConnectionString,
        string databaseName)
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

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed class MigrationSafetyContextFactory(
        DbContextOptions<DigitalProductsDbContext> options)
        : IDbContextFactory<DigitalProductsDbContext>
    {
        public DigitalProductsDbContext CreateDbContext() => new(options);
    }
}
