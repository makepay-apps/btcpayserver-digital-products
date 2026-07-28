#nullable enable
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Data;

public sealed record DigitalRecordMetadata(
    DateTimeOffset CreatedAt,
    string? BuyerEmail = null,
    string? InvoiceId = null,
    string? LookupKey = null,
    string? ProductId = null,
    string? Status = null,
    string? DisplayName = null,
    long NumericValue = 0,
    string? SearchText = null);

public sealed record DigitalRecordQuery(
    string? Search = null,
    string? ProductId = null,
    string? Status = null,
    int Page = 1,
    int PageSize = 25);

public sealed record DigitalRecordPage<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int FilteredCount,
    int TotalCount,
    int PaidCount,
    long NumericTotal,
    IReadOnlyList<DigitalRecordProductOption> Products);

public sealed record DigitalRecordProductOption(string Id, string Name);

public sealed class DigitalRecordStore(IDbContextFactory<DigitalProductsDbContext> contexts)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<T?> Get<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payload = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.Id == id)
            .Select(value => value.Payload)
            .SingleOrDefaultAsync(cancellationToken);
        return Deserialize<T>(payload);
    }

    public async Task<T?> FindByInvoice<T>(
        string storeId,
        DigitalRecordKind kind,
        string invoiceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payload = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.InvoiceId == invoiceId)
            .OrderByDescending(value => value.CreatedAt)
            .Select(value => value.Payload)
            .FirstOrDefaultAsync(cancellationToken);
        return Deserialize<T>(payload);
    }

    public async Task<T?> FindByLookup<T>(
        string storeId,
        DigitalRecordKind kind,
        string lookupKey,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payload = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.LookupKey == lookupKey)
            .Select(value => value.Payload)
            .FirstOrDefaultAsync(cancellationToken);
        return Deserialize<T>(payload);
    }

    public async Task<IReadOnlyList<T>> List<T>(
        string storeId,
        DigitalRecordKind kind,
        int skip = 0,
        int take = 500,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, 1000);
        skip = Math.Max(0, skip);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payloads = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind)
            .OrderByDescending(value => value.CreatedAt)
            .ThenByDescending(value => value.Id)
            .Skip(skip)
            .Take(take)
            .Select(value => value.Payload)
            .ToListAsync(cancellationToken);
        return payloads.Select(Deserialize<T>).Where(value => value is not null).Cast<T>().ToList();
    }

    public async Task<IReadOnlyList<T>> ListByBuyer<T>(
        string storeId,
        DigitalRecordKind kind,
        string normalizedEmail,
        int take = 500,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, 1000);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payloads = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.BuyerEmail == normalizedEmail)
            .OrderByDescending(value => value.CreatedAt)
            .ThenByDescending(value => value.Id)
            .Take(take)
            .Select(value => value.Payload)
            .ToListAsync(cancellationToken);
        return payloads.Select(Deserialize<T>).Where(value => value is not null).Cast<T>().ToList();
    }

    public async Task<IReadOnlyList<T>> ListByIds<T>(
        string storeId,
        DigitalRecordKind kind,
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        var requested = ids.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(1000)
            .ToList();
        if (requested.Count == 0) return [];
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var payloads = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && requested.Contains(value.Id))
            .OrderByDescending(value => value.CreatedAt)
            .Select(value => value.Payload)
            .ToListAsync(cancellationToken);
        return payloads.Select(Deserialize<T>).Where(value => value is not null).Cast<T>().ToList();
    }

    public async Task<bool> Any(
        string storeId,
        DigitalRecordKind kind,
        string? productId = null,
        string? lookupKey = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var query = db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind);
        if (!string.IsNullOrWhiteSpace(productId)) query = query.Where(value => value.ProductId == productId);
        if (!string.IsNullOrWhiteSpace(lookupKey)) query = query.Where(value => value.LookupKey == lookupKey);
        return await query.AnyAsync(cancellationToken);
    }

    public async Task<DigitalRecordPage<T>> Page<T>(
        string storeId,
        DigitalRecordKind kind,
        DigitalRecordQuery request,
        CancellationToken cancellationToken = default)
    {
        var pageSize = request.PageSize is 10 or 25 or 50 or 100 ? request.PageSize : 25;
        var search = Normalize(request.Search, 200);
        var productId = Normalize(request.ProductId, 128);
        var status = Normalize(request.Status, 32);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var all = db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind);
        var totalCount = await all.CountAsync(cancellationToken);
        var paidCount = await all.CountAsync(value => value.Status == "Paid", cancellationToken);
        var numericTotal = await all.SumAsync(value => value.NumericValue, cancellationToken);
        var productRows = await all
            .Where(value => value.ProductId != null)
            .Select(value => new { value.ProductId, value.DisplayName })
            .Distinct()
            .OrderBy(value => value.DisplayName ?? value.ProductId)
            .Take(1000)
            .ToListAsync(cancellationToken);
        var products = productRows
            .Select(value => new DigitalRecordProductOption(value.ProductId!, value.DisplayName ?? value.ProductId!))
            .ToList();

        var filtered = all;
        if (search is not null)
        {
            var lowered = search.ToLower();
            filtered = filtered.Where(value => value.SearchText.ToLower().Contains(lowered));
        }
        if (productId is not null) filtered = filtered.Where(value => value.ProductId == productId);
        if (status is not null) filtered = filtered.Where(value => value.Status == status);

        var filteredCount = await filtered.CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling(filteredCount / (double)pageSize));
        var page = Math.Clamp(request.Page, 1, totalPages);
        var payloads = await filtered
            .OrderByDescending(value => value.CreatedAt)
            .ThenByDescending(value => value.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(value => value.Payload)
            .ToListAsync(cancellationToken);
        var items = payloads.Select(Deserialize<T>).Where(value => value is not null).Cast<T>().ToList();
        return new DigitalRecordPage<T>(items, page, pageSize, filteredCount, totalCount, paidCount, numericTotal, products);
    }

    public async Task Save<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        T value,
        DigitalRecordMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var record = await db.Records.SingleOrDefaultAsync(
                item => item.StoreId == storeId && item.Kind == kind && item.Id == id,
                cancellationToken);
            if (record is null)
            {
                record = new DigitalRecordData { StoreId = storeId, Kind = kind, Id = id };
                db.Records.Add(record);
            }
            Apply(record, value, metadata);
            record.Version++;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 4)
            {
            }
            catch (DbUpdateException) when (attempt < 4)
            {
            }
        }

        throw new DbUpdateConcurrencyException("The digital record changed repeatedly while it was being saved.");
    }

    internal async Task<bool> InsertIfAbsent<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        T value,
        DigitalRecordMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var record = new DigitalRecordData
        {
            StoreId = storeId,
            Kind = kind,
            Id = id,
            Version = 1
        };
        Apply(record, value, metadata);

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $$"""
              INSERT INTO "BTCPayServer.Plugins.MakePay.DigitalProducts"."Records" (
                  "StoreId", "Kind", "Id", "CreatedAt", "BuyerEmail",
                  "InvoiceId", "LookupKey", "ProductId", "Status",
                  "DisplayName", "NumericValue", "SearchText", "Payload", "Version")
              VALUES (
                  {{record.StoreId}}, {{record.Kind.ToString()}}, {{record.Id}}, {{record.CreatedAt}}, {{record.BuyerEmail}},
                  {{record.InvoiceId}}, {{record.LookupKey}}, {{record.ProductId}}, {{record.Status}},
                  {{record.DisplayName}}, {{record.NumericValue}}, {{record.SearchText}}, {{record.Payload}}, {{record.Version}})
              ON CONFLICT ("StoreId", "Kind", "Id") DO NOTHING;
              """,
            cancellationToken);
        return inserted == 1;
    }

    public async Task<T?> Update<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        Func<T, bool> mutation,
        Func<T, DigitalRecordMetadata> metadata,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            var record = await db.Records.SingleOrDefaultAsync(
                item => item.StoreId == storeId && item.Kind == kind && item.Id == id,
                cancellationToken);
            if (record is null) return default;
            var value = Deserialize<T>(record.Payload);
            if (value is null || !mutation(value)) return default;
            Apply(record, value, metadata(value));
            record.Version++;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return value;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 9)
            {
            }
        }

        throw new DbUpdateConcurrencyException("The digital record changed repeatedly while it was being updated.");
    }

    public async Task Delete(
        string storeId,
        DigitalRecordKind kind,
        string id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Records
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.Id == id)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private static void Apply<T>(DigitalRecordData record, T value, DigitalRecordMetadata metadata)
    {
        record.CreatedAt = metadata.CreatedAt;
        record.BuyerEmail = NormalizeEmail(metadata.BuyerEmail);
        record.InvoiceId = metadata.InvoiceId;
        record.LookupKey = metadata.LookupKey;
        record.ProductId = metadata.ProductId;
        record.Status = metadata.Status;
        record.DisplayName = metadata.DisplayName;
        record.NumericValue = metadata.NumericValue;
        record.SearchText = (metadata.SearchText ?? "").ToLowerInvariant();
        record.Payload = JsonSerializer.Serialize(value, JsonOptions);
    }

    private static T? Deserialize<T>(string? payload) =>
        string.IsNullOrWhiteSpace(payload) ? default : JsonSerializer.Deserialize<T>(payload, JsonOptions);

    private static string? Normalize(string? value, int maximum)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Length <= maximum ? value : value[..maximum];
    }

    private static string? NormalizeEmail(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
}
