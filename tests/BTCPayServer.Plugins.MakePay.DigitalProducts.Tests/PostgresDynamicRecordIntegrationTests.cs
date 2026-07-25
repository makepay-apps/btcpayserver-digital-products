#nullable enable
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using BTCPayServer.Plugins.MakePay.LicenseManager.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class PostgresDynamicRecordIntegrationTests
{
    [Fact]
    public async Task Migration_paging_and_concurrent_license_updates_work_on_postgres()
    {
        var connectionString = Environment.GetEnvironmentVariable("MAKEPAY_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        var options = new DbContextOptionsBuilder<DigitalProductsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        var factory = new TestContextFactory(options);
        await using var setup = factory.CreateDbContext();
        await setup.Database.ExecuteSqlRawAsync(
            $"""DROP SCHEMA IF EXISTS "{DigitalProductsDbContext.Schema}" CASCADE;""");
        await setup.Database.ExecuteSqlRawAsync(DigitalRecordsSchema.CreateSql);

        try
        {
            var records = new DigitalRecordStore(factory);
            for (var index = 0; index < 80; index++)
            {
                var order = new DigitalOrder
                {
                    Id = $"order-{index:D3}",
                    StoreId = "store-integration",
                    ProductId = "guide",
                    BuyerEmail = "buyer@example.com",
                    Status = DigitalOrderStatus.Paid,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(index)
                };
                await records.Save(
                    "store-integration",
                    DigitalRecordKind.DigitalOrder,
                    order.Id,
                    order,
                    OrderMetadata(order));
            }

            var page = await records.Page<DigitalOrder>(
                "store-integration",
                DigitalRecordKind.DigitalOrder,
                new DigitalRecordQuery(Page: 2, PageSize: 25));
            Assert.Equal(80, page.TotalCount);
            Assert.Equal(25, page.Items.Count);

            var license = new ManagedLicense
            {
                Id = "license-integration",
                StoreId = "store-integration",
                ProductId = "product-a",
                CustomerEmail = "buyer@example.com",
                KeyHash = "integration-key-hash",
                ProtectedKey = "protected",
                MaxActivations = 1
            };
            await records.Save(
                "store-integration",
                DigitalRecordKind.ManagedLicense,
                license.Id,
                license,
                LicenseMetadata(license));

            using var firstReadBarrier = new Barrier(2);
            async Task Activate(string instance)
            {
                var firstAttempt = true;
                await records.Update<ManagedLicense>(
                    "store-integration",
                    DigitalRecordKind.ManagedLicense,
                    license.Id,
                    current =>
                    {
                        if (firstAttempt)
                        {
                            firstAttempt = false;
                            Assert.True(firstReadBarrier.SignalAndWait(TimeSpan.FromSeconds(10)));
                        }
                        if (current.Activations.Count < current.MaxActivations)
                            current.Activations.Add(new LicenseActivation
                            {
                                InstanceHash = instance,
                                ActivatedAt = DateTimeOffset.UtcNow,
                                LastSeenAt = DateTimeOffset.UtcNow
                            });
                        return true;
                    },
                    LicenseMetadata);
            }

            await Task.WhenAll(
                Task.Run(() => Activate("instance-a")),
                Task.Run(() => Activate("instance-b")));
            var saved = await records.Get<ManagedLicense>(
                "store-integration",
                DigitalRecordKind.ManagedLicense,
                license.Id);
            Assert.NotNull(saved);
            Assert.Single(saved.Activations);
        }
        finally
        {
            await setup.Database.ExecuteSqlRawAsync(
                $"""DROP SCHEMA IF EXISTS "{DigitalProductsDbContext.Schema}" CASCADE;""");
        }
    }

    private static DigitalRecordMetadata OrderMetadata(DigitalOrder value) => new(
        value.CreatedAt,
        value.BuyerEmail,
        value.InvoiceId,
        ProductId: value.ProductId,
        Status: value.Status.ToString(),
        DisplayName: value.ProductId,
        SearchText: $"{value.Id} {value.BuyerEmail} {value.ProductId}");

    private static DigitalRecordMetadata LicenseMetadata(ManagedLicense value) => new(
        value.IssuedAt,
        value.CustomerEmail,
        value.InvoiceId,
        value.KeyHash,
        value.ProductId,
        value.Status.ToString(),
        value.ProductId,
        value.Activations.Count,
        $"{value.Id} {value.CustomerEmail} {value.ProductId}");

    private sealed class TestContextFactory(DbContextOptions<DigitalProductsDbContext> options)
        : IDbContextFactory<DigitalProductsDbContext>
    {
        public DigitalProductsDbContext CreateDbContext() => new(options);
    }
}
