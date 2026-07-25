#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Data;

public sealed class DigitalProductsDbContext(DbContextOptions<DigitalProductsDbContext> options) : DbContext(options)
{
    public const string Schema = "BTCPayServer.Plugins.MakePay.DigitalProducts";

    public DbSet<DigitalRecordData> Records => Set<DigitalRecordData>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(Schema);
        var record = builder.Entity<DigitalRecordData>();
        record.ToTable("Records");
        record.HasKey(value => new { value.StoreId, value.Kind, value.Id });
        record.Property(value => value.Kind).HasConversion<string>().HasMaxLength(32);
        record.Property(value => value.StoreId).HasMaxLength(64);
        record.Property(value => value.Id).HasMaxLength(128);
        record.Property(value => value.BuyerEmail).HasMaxLength(320);
        record.Property(value => value.InvoiceId).HasMaxLength(128);
        record.Property(value => value.LookupKey).HasMaxLength(256);
        record.Property(value => value.ProductId).HasMaxLength(128);
        record.Property(value => value.Status).HasMaxLength(32);
        record.Property(value => value.DisplayName).HasMaxLength(240);
        record.Property(value => value.Version).IsConcurrencyToken();
        record.HasIndex(value => new { value.StoreId, value.Kind, value.CreatedAt });
        record.HasIndex(value => new { value.StoreId, value.Kind, value.BuyerEmail, value.CreatedAt });
        record.HasIndex(value => new { value.StoreId, value.Kind, value.InvoiceId });
        record.HasIndex(value => new { value.StoreId, value.Kind, value.LookupKey });
        record.HasIndex(value => new { value.StoreId, value.Kind, value.ProductId, value.Status });
    }
}

public sealed class DigitalProductsDbContextFactory(
    IOptions<DatabaseOptions> databaseOptions,
    ILoggerFactory loggerFactory)
    : BaseDbContextFactory<DigitalProductsDbContext>(databaseOptions, "MakePayDigitalProducts")
{
    public override DigitalProductsDbContext CreateContext(
        Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null)
    {
        var builder = new DbContextOptionsBuilder<DigitalProductsDbContext>();
        builder.UseLoggerFactory(loggerFactory);
        ConfigureBuilder(builder, npgsqlOptionsAction);
        return new DigitalProductsDbContext(builder.Options);
    }
}

public enum DigitalRecordKind
{
    DigitalOrder,
    DigitalCheckout,
    LicenseOrder,
    ManagedLicense
}

public sealed class DigitalRecordData
{
    public string StoreId { get; set; } = "";
    public DigitalRecordKind Kind { get; set; }
    public string Id { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? BuyerEmail { get; set; }
    public string? InvoiceId { get; set; }
    public string? LookupKey { get; set; }
    public string? ProductId { get; set; }
    public string? Status { get; set; }
    public string? DisplayName { get; set; }
    public long NumericValue { get; set; }
    public string SearchText { get; set; } = "";
    public string Payload { get; set; } = "";
    public long Version { get; set; }
}
