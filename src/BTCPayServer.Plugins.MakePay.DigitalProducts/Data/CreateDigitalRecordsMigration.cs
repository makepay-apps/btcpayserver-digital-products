#nullable enable
using BTCPayServer.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Data;

public sealed class CreateDigitalRecordsMigration()
    : MigrationBase<ApplicationDbContext>("20260725000000_makepay_digital_records")
{
    public override Task MigrateAsync(
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlRawAsync(
            DigitalRecordsSchema.CreateSql,
            cancellationToken);
}

public static class DigitalRecordsSchema
{
    public static readonly string CreateSql =
        $$"""
              CREATE SCHEMA IF NOT EXISTS "{{DigitalProductsDbContext.Schema}}";
              CREATE TABLE IF NOT EXISTS "{{DigitalProductsDbContext.Schema}}"."Records" (
                  "StoreId" character varying({{DigitalRecordData.StoreIdMaxLength}}) NOT NULL,
                  "Kind" character varying({{DigitalRecordData.KindMaxLength}}) NOT NULL,
                  "Id" character varying({{DigitalRecordData.IdMaxLength}}) NOT NULL,
                  "CreatedAt" timestamp with time zone NOT NULL,
                  "BuyerEmail" character varying({{DigitalRecordData.BuyerEmailMaxLength}}),
                  "InvoiceId" character varying({{DigitalRecordData.InvoiceIdMaxLength}}),
                  "LookupKey" character varying({{DigitalRecordData.LookupKeyMaxLength}}),
                  "ProductId" character varying({{DigitalRecordData.ProductIdMaxLength}}),
                  "Status" character varying({{DigitalRecordData.StatusMaxLength}}),
                  "DisplayName" character varying({{DigitalRecordData.DisplayNameMaxLength}}),
                  "NumericValue" bigint NOT NULL DEFAULT 0,
                  "SearchText" text NOT NULL,
                  "Payload" text NOT NULL,
                  "Version" bigint NOT NULL DEFAULT 0,
                  CONSTRAINT "PK_Records" PRIMARY KEY ("StoreId", "Kind", "Id")
              );
              CREATE INDEX IF NOT EXISTS "IX_Records_Store_Kind_Created"
                  ON "{{DigitalProductsDbContext.Schema}}"."Records" ("StoreId", "Kind", "CreatedAt" DESC);
              CREATE INDEX IF NOT EXISTS "IX_Records_Store_Kind_Buyer_Created"
                  ON "{{DigitalProductsDbContext.Schema}}"."Records" ("StoreId", "Kind", "BuyerEmail", "CreatedAt" DESC);
              CREATE INDEX IF NOT EXISTS "IX_Records_Store_Kind_Invoice"
                  ON "{{DigitalProductsDbContext.Schema}}"."Records" ("StoreId", "Kind", "InvoiceId");
              CREATE INDEX IF NOT EXISTS "IX_Records_Store_Kind_Lookup"
                  ON "{{DigitalProductsDbContext.Schema}}"."Records" ("StoreId", "Kind", "LookupKey");
              CREATE INDEX IF NOT EXISTS "IX_Records_Store_Kind_Product_Status"
                  ON "{{DigitalProductsDbContext.Schema}}"."Records" ("StoreId", "Kind", "ProductId", "Status");
              """;
}
