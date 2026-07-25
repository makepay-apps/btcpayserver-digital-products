#nullable enable
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using BTCPayServer.Plugins.MakePay.LicenseManager.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class DynamicRecordStoreTests
{
    [Fact]
    public async Task Orders_are_stored_as_individual_rows_and_paged_before_deserialization()
    {
        var (store, factory) = Fixture();
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        for (var index = 0; index < 250; index++)
        {
            var order = new DigitalOrder
            {
                Id = $"order-{index:D3}",
                StoreId = "store-a",
                ProductId = index % 2 == 0 ? "guide" : "course",
                BuyerEmail = $"buyer-{index}@example.com",
                Status = index % 3 == 0 ? DigitalOrderStatus.Paid : DigitalOrderStatus.Pending,
                CreatedAt = start.AddSeconds(index),
                DownloadCount = index
            };
            await store.Save(
                "store-a",
                DigitalRecordKind.DigitalOrder,
                order.Id,
                order,
                Metadata(order));
        }

        var page = await store.Page<DigitalOrder>(
            "store-a",
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(ProductId: "guide", Page: 3, PageSize: 25));

        Assert.Equal(250, page.TotalCount);
        Assert.Equal(125, page.FilteredCount);
        Assert.Equal(25, page.Items.Count);
        Assert.All(page.Items, order => Assert.Equal("guide", order.ProductId));
        await using var db = factory.CreateDbContext();
        Assert.Equal(250, await db.Records.CountAsync());
        Assert.Equal(250, await db.Records.Select(value => value.Id).Distinct().CountAsync());
    }

    [Fact]
    public async Task Concurrent_activation_updates_cannot_exceed_the_license_limit()
    {
        var (store, _) = Fixture();
        var license = new ManagedLicense
        {
            Id = "license-a",
            StoreId = "store-a",
            ProductId = "product-a",
            CustomerEmail = "buyer@example.com",
            KeyHash = "key-hash",
            ProtectedKey = "protected",
            MaxActivations = 1
        };
        await store.Save(
            "store-a",
            DigitalRecordKind.ManagedLicense,
            license.Id,
            license,
            Metadata(license));

        using var firstReadBarrier = new Barrier(2);
        var successes = 0;
        async Task Activate(string instance)
        {
            var firstAttempt = true;
            var updated = await store.Update<ManagedLicense>(
                "store-a",
                DigitalRecordKind.ManagedLicense,
                license.Id,
                current =>
                {
                    if (firstAttempt)
                    {
                        firstAttempt = false;
                        Assert.True(firstReadBarrier.SignalAndWait(TimeSpan.FromSeconds(5)));
                    }
                    if (current.Activations.Count >= current.MaxActivations) return true;
                    current.Activations.Add(new LicenseActivation
                    {
                        InstanceHash = instance,
                        ActivatedAt = DateTimeOffset.UtcNow,
                        LastSeenAt = DateTimeOffset.UtcNow
                    });
                    return true;
                },
                Metadata);
            if (updated?.Activations.Any(value => value.InstanceHash == instance) is true)
                Interlocked.Increment(ref successes);
        }

        await Task.WhenAll(
            Task.Run(() => Activate("instance-a")),
            Task.Run(() => Activate("instance-b")));

        var saved = await store.Get<ManagedLicense>(
            "store-a",
            DigitalRecordKind.ManagedLicense,
            license.Id);
        Assert.NotNull(saved);
        Assert.Single(saved.Activations);
        Assert.Equal(1, successes);
    }

    private static (DigitalRecordStore Store, TestContextFactory Factory) Fixture()
    {
        var options = new DbContextOptionsBuilder<DigitalProductsDbContext>()
            .UseInMemoryDatabase("makepay-records-" + Guid.NewGuid().ToString("N"))
            .Options;
        var factory = new TestContextFactory(options);
        return (new DigitalRecordStore(factory), factory);
    }

    private static DigitalRecordMetadata Metadata(DigitalOrder order) => new(
        order.CreatedAt,
        order.BuyerEmail,
        order.InvoiceId,
        ProductId: order.ProductId,
        Status: order.Status.ToString(),
        DisplayName: order.ProductId,
        NumericValue: order.DownloadCount,
        SearchText: $"{order.Id} {order.BuyerEmail} {order.ProductId}");

    private static DigitalRecordMetadata Metadata(ManagedLicense license) => new(
        license.IssuedAt,
        license.CustomerEmail,
        license.InvoiceId,
        license.KeyHash,
        license.ProductId,
        license.Status.ToString(),
        license.ProductId,
        license.Activations.Count,
        $"{license.Id} {license.CustomerEmail} {license.ProductId}");

    private sealed class TestContextFactory(DbContextOptions<DigitalProductsDbContext> options)
        : IDbContextFactory<DigitalProductsDbContext>
    {
        public DigitalProductsDbContext CreateDbContext() => new(options);
    }
}
