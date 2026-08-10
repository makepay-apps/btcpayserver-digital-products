#nullable enable
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    [Fact]
    public async Task Oversized_legacy_values_remain_distinct_queryable_and_complete()
    {
        if (!database.Available) return;

        var storeId = $"oversized-{Guid.NewGuid():N}";
        var sharedIdPrefix = new string('i', 140);
        var sharedEmailPrefix = new string('e', 330);
        var sharedInvoicePrefix = new string('v', 140);
        var sharedLookupPrefix = new string('k', 270);
        var sharedProductPrefix = new string('p', 140);
        var displayName = string.Concat(Enumerable.Repeat("\U0001F4E6", 241));
        var first = Order(sharedIdPrefix + "-a", DigitalOrderStatus.Paid, 1);
        first.StoreId = storeId;
        first.BuyerEmail = sharedEmailPrefix + "-a@example.com";
        first.InvoiceId = sharedInvoicePrefix + "-a";
        first.ProductId = sharedProductPrefix + "-a";
        first.ProductSnapshot = new DigitalProductSnapshot
        {
            Id = first.ProductId,
            Name = displayName
        };
        var second = Order(sharedIdPrefix + "-b", DigitalOrderStatus.Paid, 2);
        second.StoreId = storeId;
        second.BuyerEmail = sharedEmailPrefix + "-b@example.com";
        second.InvoiceId = sharedInvoicePrefix + "-b";
        second.ProductId = sharedProductPrefix + "-b";
        second.ProductSnapshot = new DigitalProductSnapshot
        {
            Id = second.ProductId,
            Name = displayName
        };
        var firstLookup = sharedLookupPrefix + "-a";
        var secondLookup = sharedLookupPrefix + "-b";
        IReadOnlyCollection<DigitalOrder> legacy = [first, second];
        var clearCount = 0;

        DigitalRecordMetadata OversizedMetadata(DigitalOrder value) => new(
            value.CreatedAt,
            value.BuyerEmail,
            value.InvoiceId,
            value.Id == first.Id ? firstLookup : secondLookup,
            value.ProductId,
            value.Status.ToString(),
            value.ProductSnapshot?.Name,
            value.DownloadCount,
            $"{value.Id} {value.BuyerEmail} {value.InvoiceId} {value.ProductId}");

        var factory = database.CreateFactory();
        var records = new DigitalRecordStore(factory);
        var service = new DynamicRecordMigrationService(factory, records);
        await service.Ensure(
            storeId,
            DigitalRecordKind.DigitalOrder,
            () => Task.FromResult(legacy),
            value => value.Id,
            OversizedMetadata,
            () =>
            {
                legacy = [];
                clearCount++;
                return Task.CompletedTask;
            });

        Assert.Empty(legacy);
        Assert.Equal(1, clearCount);
        var importedFirst = await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, first.Id);
        var importedSecond = await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, second.Id);
        Assert.NotNull(importedFirst);
        Assert.NotNull(importedSecond);
        Assert.Equal(first.Id, importedFirst.Id);
        Assert.Equal(first.BuyerEmail, importedFirst.BuyerEmail);
        Assert.Equal(first.InvoiceId, importedFirst.InvoiceId);
        Assert.Equal(first.ProductId, importedFirst.ProductId);
        Assert.Equal(displayName, importedFirst.ProductSnapshot?.Name);
        Assert.Equal(second.Id, importedSecond.Id);
        Assert.Equal(first.Id, (await records.FindByInvoice<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, first.InvoiceId))?.Id);
        Assert.Equal(second.Id, (await records.FindByInvoice<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, second.InvoiceId))?.Id);
        Assert.Equal(first.Id, (await records.FindByLookup<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, firstLookup))?.Id);
        Assert.Equal(second.Id, (await records.FindByLookup<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, secondLookup))?.Id);
        Assert.Equal(first.Id, Assert.Single(await records.ListByBuyer<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            first.BuyerEmail.ToLowerInvariant())).Id);
        Assert.Equal(second.Id, Assert.Single(await records.ListByBuyer<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            second.BuyerEmail.ToLowerInvariant())).Id);
        Assert.Equal(2, (await records.ListByIds<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            [first.Id, second.Id])).Count);
        Assert.True(await records.Any(
            storeId,
            DigitalRecordKind.DigitalOrder,
            first.ProductId,
            firstLookup));
        var firstPage = await records.Page<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(ProductId: first.ProductId));
        var secondPage = await records.Page<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(ProductId: second.ProductId));
        Assert.Equal(first.Id, Assert.Single(firstPage.Items).Id);
        Assert.Equal(second.Id, Assert.Single(secondPage.Items).Id);

        await using (var db = factory.CreateDbContext())
        {
            var rows = await db.Records
                .Where(value => value.StoreId == storeId && value.Kind == DigitalRecordKind.DigitalOrder)
                .OrderBy(value => value.Id)
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.InRange(row.Id.EnumerateRunes().Count(), 1, 128);
                Assert.InRange(row.BuyerEmail!.EnumerateRunes().Count(), 1, 320);
                Assert.InRange(row.InvoiceId!.EnumerateRunes().Count(), 1, 128);
                Assert.InRange(row.LookupKey!.EnumerateRunes().Count(), 1, 256);
                Assert.InRange(row.ProductId!.EnumerateRunes().Count(), 1, 128);
                Assert.Equal(240, row.DisplayName!.EnumerateRunes().Count());
            });
        }

        var updated = await records.Update<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            first.Id,
            value =>
            {
                value.DownloadCount++;
                return true;
            },
            OversizedMetadata);
        Assert.Equal(2, updated?.DownloadCount);
        Assert.Equal(displayName, updated?.ProductSnapshot?.Name);
        await records.Delete(storeId, DigitalRecordKind.DigitalOrder, second.Id);
        Assert.Null(await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, second.Id));
        Assert.NotNull(await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, first.Id));
    }

    [Fact]
    public async Task Collision_shaped_and_nul_legacy_values_import_without_loss()
    {
        if (!database.Available) return;

        var storeId = $"encoded-{Guid.NewGuid():N}";
        var oversizedId = new string('x', 140);
        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(oversizedId)))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var collisionShapedId = "~mpdp1~" + digest;
        var nulId = "nul\0id";
        var oversized = Order(oversizedId, DigitalOrderStatus.Paid, 1);
        oversized.StoreId = storeId;
        oversized.ProductId = "  " + new string('p', 140) + "  ";
        var collisionShaped = Order(collisionShapedId, DigitalOrderStatus.Paid, 2);
        collisionShaped.StoreId = storeId;
        var withNul = Order(nulId, DigitalOrderStatus.Paid, 3);
        withNul.StoreId = storeId;
        withNul.BuyerEmail = "buyer\0@example.com";
        withNul.InvoiceId = "invoice\0value";
        withNul.ProductId = "product\0value";
        withNul.ProductSnapshot = new DigitalProductSnapshot
        {
            Id = withNul.ProductId,
            Name = "display\0name"
        };
        const string nulLookup = "lookup\0value";
        IReadOnlyCollection<DigitalOrder> legacy = [oversized, collisionShaped, withNul];

        DigitalRecordMetadata MetadataWithEdgeValues(DigitalOrder value) => new(
            value.CreatedAt,
            value.BuyerEmail,
            value.InvoiceId,
            value.Id == nulId ? nulLookup : $"lookup-{value.DownloadCount}",
            value.ProductId,
            value.Status.ToString(),
            value.ProductSnapshot?.Name,
            value.DownloadCount,
            $"{value.Id} {value.BuyerEmail} {value.InvoiceId} {value.ProductId} {value.ProductSnapshot?.Name}");

        var factory = database.CreateFactory();
        var records = new DigitalRecordStore(factory);
        var service = new DynamicRecordMigrationService(factory, records);
        await service.Ensure(
            storeId,
            DigitalRecordKind.DigitalOrder,
            () => Task.FromResult(legacy),
            value => value.Id,
            MetadataWithEdgeValues,
            () =>
            {
                legacy = [];
                return Task.CompletedTask;
            });

        Assert.Empty(legacy);
        Assert.Equal(oversizedId, (await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, oversizedId))?.Id);
        Assert.Equal(collisionShapedId, (await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, collisionShapedId))?.Id);
        Assert.Equal(nulId, (await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, nulId))?.Id);
        Assert.Equal(nulId, (await records.FindByInvoice<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, withNul.InvoiceId))?.Id);
        Assert.Equal(nulId, (await records.FindByLookup<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, nulLookup))?.Id);
        Assert.Equal(nulId, Assert.Single(await records.ListByBuyer<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            withNul.BuyerEmail)).Id);
        Assert.True(await records.Any(storeId, DigitalRecordKind.DigitalOrder, withNul.ProductId, nulLookup));
        var oversizedPage = await records.Page<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(ProductId: oversized.ProductId),
            value => new DigitalRecordProductOption(
                value.ProductId,
                value.ProductSnapshot?.Name ?? value.ProductId));
        Assert.Equal(oversizedId, Assert.Single(oversizedPage.Items).Id);
        Assert.Contains(oversizedPage.Products, value => value.Id == oversized.ProductId);

        await using var db = factory.CreateDbContext();
        var rows = await db.Records
            .Where(value => value.StoreId == storeId && value.Kind == DigitalRecordKind.DigitalOrder)
            .ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(3, rows.Select(value => value.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(rows, value => value.SearchText.Contains('\0'));
    }

    [Fact]
    public async Task Existing_v171_reserved_shape_is_backfilled_without_hiding_or_duplicating_records()
    {
        if (!database.Available) return;

        var storeId = $"reserved-backfill-{Guid.NewGuid():N}";
        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("reserved-literal")))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var reservedLiteral = "~mpdp1~" + digest;
        var reservedEmail = reservedLiteral.ToLowerInvariant();
        var prefixEmail = "~mpdp1~alice@example.com";
        var raw = Order(reservedLiteral, DigitalOrderStatus.Paid, 4);
        raw.StoreId = storeId;
        raw.BuyerEmail = reservedLiteral;
        raw.InvoiceId = reservedLiteral;
        raw.ProductId = reservedLiteral;
        raw.ProductSnapshot = new DigitalProductSnapshot { Id = reservedLiteral, Name = "Reserved literal" };
        var ordinaryPrefix = Order("ordinary-prefix-email", DigitalOrderStatus.Paid, 1);
        ordinaryPrefix.StoreId = storeId;
        ordinaryPrefix.BuyerEmail = prefixEmail;

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var factory = database.CreateFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Records.AddRange(
                new DigitalRecordData
                {
                    StoreId = storeId,
                    Kind = DigitalRecordKind.DigitalOrder,
                    Id = reservedLiteral,
                    CreatedAt = raw.CreatedAt,
                    BuyerEmail = reservedEmail,
                    InvoiceId = reservedLiteral,
                    LookupKey = reservedLiteral,
                    ProductId = reservedLiteral,
                    Status = raw.Status.ToString(),
                    DisplayName = raw.ProductSnapshot.Name,
                    NumericValue = raw.DownloadCount,
                    SearchText = reservedLiteral.ToLowerInvariant(),
                    Payload = JsonSerializer.Serialize(raw, json),
                    Version = 3
                },
                new DigitalRecordData
                {
                    StoreId = storeId,
                    Kind = DigitalRecordKind.DigitalOrder,
                    Id = ordinaryPrefix.Id,
                    CreatedAt = ordinaryPrefix.CreatedAt,
                    BuyerEmail = prefixEmail,
                    ProductId = ordinaryPrefix.ProductId,
                    Status = ordinaryPrefix.Status.ToString(),
                    DisplayName = ordinaryPrefix.ProductId,
                    NumericValue = ordinaryPrefix.DownloadCount,
                    SearchText = prefixEmail,
                    Payload = JsonSerializer.Serialize(ordinaryPrefix, json),
                    Version = 2
                });
            await db.SaveChangesAsync();
        }

        DigitalRecordMetadata ReservedMetadata(DigitalOrder value) => new(
            value.CreatedAt,
            value.BuyerEmail,
            value.InvoiceId,
            value.Id == reservedLiteral ? reservedLiteral : null,
            value.ProductId,
            value.Status.ToString(),
            value.ProductSnapshot?.Name ?? value.ProductId,
            value.DownloadCount,
            $"{value.Id} {value.BuyerEmail} {value.InvoiceId} {value.ProductId}");

        var records = new DigitalRecordStore(factory);
        var service = new DynamicRecordMigrationService(factory, records);
        await service.Ensure(
            storeId,
            DigitalRecordKind.DigitalOrder,
            () => Task.FromResult<IReadOnlyCollection<DigitalOrder>>([]),
            value => value.Id,
            ReservedMetadata,
            () => Task.CompletedTask);

        Assert.Equal(reservedLiteral, (await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, reservedLiteral))?.Id);
        Assert.Equal(reservedLiteral, (await records.FindByInvoice<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, reservedLiteral))?.Id);
        Assert.Equal(reservedLiteral, (await records.FindByLookup<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, reservedLiteral))?.Id);
        Assert.Equal(reservedLiteral, Assert.Single(await records.ListByBuyer<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            reservedLiteral)).Id);
        Assert.True(await records.Any(storeId, DigitalRecordKind.DigitalOrder, reservedLiteral, reservedLiteral));
        var page = await records.Page<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(ProductId: reservedLiteral),
            value => new DigitalRecordProductOption(
                value.ProductId,
                value.ProductSnapshot?.Name ?? value.ProductId));
        Assert.Equal(reservedLiteral, Assert.Single(page.Items).Id);
        Assert.Contains(page.Products, value => value.Id == reservedLiteral);
        Assert.Equal(ordinaryPrefix.Id, Assert.Single(await records.ListByBuyer<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            prefixEmail)).Id);

        await using (var db = factory.CreateDbContext())
        {
            var rows = await db.Records
                .Where(value => value.StoreId == storeId && value.Kind == DigitalRecordKind.DigitalOrder)
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.DoesNotContain(rows, value => value.Id == reservedLiteral);
            Assert.Contains(rows, value => value.Id == ordinaryPrefix.Id && value.BuyerEmail == prefixEmail);
        }

        raw.DownloadCount = 8;
        await records.Save(storeId, DigitalRecordKind.DigitalOrder, raw.Id, raw, ReservedMetadata(raw));
        Assert.Equal(8, (await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, raw.Id))?.DownloadCount);
        var updated = await records.Update<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            raw.Id,
            value =>
            {
                value.DownloadCount++;
                return true;
            },
            ReservedMetadata);
        Assert.Equal(9, updated?.DownloadCount);
        await records.Delete(storeId, DigitalRecordKind.DigitalOrder, raw.Id);
        Assert.Null(await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, raw.Id));
        Assert.NotNull(await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, ordinaryPrefix.Id));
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
