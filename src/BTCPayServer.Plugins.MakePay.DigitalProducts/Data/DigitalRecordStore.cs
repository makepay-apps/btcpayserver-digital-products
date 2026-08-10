#nullable enable
using System.Security.Cryptography;
using System.Text;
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
    // This prefix is part of the persisted key format. Inputs matching the
    // complete encoded shape are encoded too, so encoded and literal keys are
    // disjoint. DynamicRecordMigrationService backfills pre-v1.7.2 raw rows.
    private const string EncodedKeyPrefix = "~mpdp1~";

    public async Task<T?> Get<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        CancellationToken cancellationToken = default)
    {
        id = BoundExactKey(id, DigitalRecordData.IdMaxLength);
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
        invoiceId = BoundExactKey(invoiceId, DigitalRecordData.InvoiceIdMaxLength);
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
        lookupKey = BoundExactKey(lookupKey, DigitalRecordData.LookupKeyMaxLength);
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
        normalizedEmail = NormalizeEmail(normalizedEmail) ?? "";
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
            .Select(value => BoundExactKey(value, DigitalRecordData.IdMaxLength))
            .Distinct(StringComparer.Ordinal)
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
        if (!string.IsNullOrWhiteSpace(productId))
        {
            productId = BoundExactKey(productId, DigitalRecordData.ProductIdMaxLength);
            query = query.Where(value => value.ProductId == productId);
        }
        if (!string.IsNullOrWhiteSpace(lookupKey))
        {
            lookupKey = BoundExactKey(lookupKey, DigitalRecordData.LookupKeyMaxLength);
            query = query.Where(value => value.LookupKey == lookupKey);
        }
        return await query.AnyAsync(cancellationToken);
    }

    public async Task<DigitalRecordPage<T>> Page<T>(
        string storeId,
        DigitalRecordKind kind,
        DigitalRecordQuery request,
        Func<T, DigitalRecordProductOption?>? productOption = null,
        CancellationToken cancellationToken = default)
    {
        var pageSize = request.PageSize is 10 or 25 or 50 or 100 ? request.PageSize : 25;
        var search = Normalize(request.Search, 200);
        var productId = NormalizeExactFilter(request.ProductId, DigitalRecordData.ProductIdMaxLength);
        var status = Normalize(request.Status, DigitalRecordData.StatusMaxLength);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var all = db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind);
        var totalCount = await all.CountAsync(cancellationToken);
        var paidCount = await all.CountAsync(value => value.Status == "Paid", cancellationToken);
        var numericTotal = await all.SumAsync(value => value.NumericValue, cancellationToken);
        var productRows = await all
            .Where(value => value.ProductId != null)
            .GroupBy(value => new { value.ProductId, value.DisplayName })
            .Select(group => new
            {
                group.Key.ProductId,
                group.Key.DisplayName,
                Payload = group.OrderByDescending(value => value.CreatedAt)
                    .Select(value => value.Payload)
                    .First()
            })
            .OrderBy(value => value.DisplayName ?? value.ProductId)
            .Take(1000)
            .ToListAsync(cancellationToken);
        var products = productRows
            .Select(value =>
            {
                if (productOption is not null && IsEncodedExactKey(value.ProductId!))
                {
                    var item = Deserialize<T>(value.Payload);
                    if (item is not null && productOption(item) is { } original)
                        return original;
                }

                return new DigitalRecordProductOption(value.ProductId!, value.DisplayName ?? value.ProductId!);
            })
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
        id = BoundExactKey(id, DigitalRecordData.IdMaxLength);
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
        Func<T, string> logicalId,
        CancellationToken cancellationToken = default)
    {
        var originalId = id;
        id = BoundExactKey(originalId, DigitalRecordData.IdMaxLength);
        var record = new DigitalRecordData
        {
            StoreId = storeId,
            Kind = kind,
            Id = id,
            Version = 1
        };
        Apply(record, value, metadata);

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var inserted = await InsertRowIfAbsent(db, record, cancellationToken);
        if (inserted == 1) return true;

        var existingPayload = await db.Records.AsNoTracking()
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.Id == id)
            .Select(value => value.Payload)
            .SingleAsync(cancellationToken);
        var existing = Deserialize<T>(existingPayload);
        if (existing is null || !string.Equals(logicalId(existing), originalId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The legacy record's indexed ID conflicts with a different record. The legacy collection was preserved.");
        return false;
    }

    internal async Task ReindexReservedKeys<T>(
        string storeId,
        DigitalRecordKind kind,
        Func<T, string> logicalId,
        Func<T, DigitalRecordMetadata> metadata,
        CancellationToken cancellationToken = default)
    {
        List<DigitalRecordData> candidates;
        await using (var snapshot = await contexts.CreateDbContextAsync(cancellationToken))
        {
            candidates = await snapshot.Records.AsNoTracking()
                .Where(value => value.StoreId == storeId && value.Kind == kind &&
                    (value.Id.StartsWith(EncodedKeyPrefix) ||
                     value.BuyerEmail != null && value.BuyerEmail.StartsWith(EncodedKeyPrefix) ||
                     value.InvoiceId != null && value.InvoiceId.StartsWith(EncodedKeyPrefix) ||
                     value.LookupKey != null && value.LookupKey.StartsWith(EncodedKeyPrefix) ||
                     value.ProductId != null && value.ProductId.StartsWith(EncodedKeyPrefix)))
                .ToListAsync(cancellationToken);
        }

        foreach (var source in candidates)
        {
            var item = Deserialize<T>(source.Payload);
            if (item is null) continue;

            var expectedId = BoundExactKey(logicalId(item), DigitalRecordData.IdMaxLength);
            var expected = new DigitalRecordData
            {
                StoreId = storeId,
                Kind = kind,
                Id = expectedId,
                Version = source.Version + 1
            };
            Apply(expected, item, metadata(item));
            // Reindexing must never rewrite the authoritative payload.
            expected.Payload = source.Payload;

            var projectionChanged = source.Id != expected.Id ||
                                    source.BuyerEmail != expected.BuyerEmail ||
                                    source.InvoiceId != expected.InvoiceId ||
                                    source.LookupKey != expected.LookupKey ||
                                    source.ProductId != expected.ProductId;
            if (!projectionChanged) continue;

            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (source.Id != expected.Id)
            {
                var inserted = await InsertRowIfAbsent(db, expected, cancellationToken);
                if (inserted == 0)
                {
                    var existingPayload = await db.Records.AsNoTracking()
                        .Where(value => value.StoreId == storeId && value.Kind == kind && value.Id == expected.Id)
                        .Select(value => value.Payload)
                        .SingleAsync(cancellationToken);
                    var existing = Deserialize<T>(existingPayload);
                    if (existing is null ||
                        !string.Equals(logicalId(existing), logicalId(item), StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            "An existing indexed record conflicts with the reserved-key compatibility backfill.");
                }

                var deleted = await db.Records
                    .Where(value => value.StoreId == storeId && value.Kind == kind &&
                                    value.Id == source.Id && value.Version == source.Version)
                    .ExecuteDeleteAsync(cancellationToken);
                if (deleted != 1)
                    throw new DbUpdateConcurrencyException(
                        "The indexed record changed while its reserved key was being backfilled.");
            }
            else
            {
                var current = await db.Records.SingleAsync(
                    value => value.StoreId == storeId && value.Kind == kind && value.Id == source.Id,
                    cancellationToken);
                if (current.Version != source.Version)
                    throw new DbUpdateConcurrencyException(
                        "The indexed record changed while its projections were being backfilled.");
                Apply(current, item, metadata(item));
                current.Payload = source.Payload;
                current.Version++;
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task<T?> Update<T>(
        string storeId,
        DigitalRecordKind kind,
        string id,
        Func<T, bool> mutation,
        Func<T, DigitalRecordMetadata> metadata,
        CancellationToken cancellationToken = default)
    {
        id = BoundExactKey(id, DigitalRecordData.IdMaxLength);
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
        id = BoundExactKey(id, DigitalRecordData.IdMaxLength);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Records
            .Where(value => value.StoreId == storeId && value.Kind == kind && value.Id == id)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private static void Apply<T>(DigitalRecordData record, T value, DigitalRecordMetadata metadata)
    {
        record.CreatedAt = metadata.CreatedAt;
        record.BuyerEmail = NormalizeEmail(metadata.BuyerEmail);
        record.InvoiceId = BoundOptionalExactKey(metadata.InvoiceId, DigitalRecordData.InvoiceIdMaxLength);
        record.LookupKey = BoundOptionalExactKey(metadata.LookupKey, DigitalRecordData.LookupKeyMaxLength);
        record.ProductId = BoundOptionalExactKey(metadata.ProductId, DigitalRecordData.ProductIdMaxLength);
        record.Status = BoundProjection(metadata.Status, DigitalRecordData.StatusMaxLength);
        record.DisplayName = BoundProjection(metadata.DisplayName, DigitalRecordData.DisplayNameMaxLength);
        record.NumericValue = metadata.NumericValue;
        record.SearchText = (metadata.SearchText ?? "")
            .Replace("\0", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        record.Payload = JsonSerializer.Serialize(value, JsonOptions);
    }

    private static Task<int> InsertRowIfAbsent(
        DigitalProductsDbContext db,
        DigitalRecordData record,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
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

    private static T? Deserialize<T>(string? payload) =>
        string.IsNullOrWhiteSpace(payload) ? default : JsonSerializer.Deserialize<T>(payload, JsonOptions);

    private static string? Normalize(string? value, int maximum)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return null;
        return BoundProjection(value, maximum);
    }

    private static string? NormalizeExactFilter(string? value, int maximum)
    {
        return string.IsNullOrWhiteSpace(value) ? null : BoundExactKey(value, maximum);
    }

    private static string? NormalizeEmail(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : BoundExactKey(value.Trim().ToLowerInvariant(), DigitalRecordData.BuyerEmailMaxLength);

    private static string BoundExactKey(string value, int maximum)
    {
        if (!value.Contains('\0') &&
            !IsEncodedExactKey(value) &&
            value.EnumerateRunes().Count() <= maximum)
            return value;

        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var encoded = EncodedKeyPrefix + digest;
        if (encoded.Length > maximum)
            throw new ArgumentOutOfRangeException(nameof(maximum), "The indexed-key column is too short for the persisted encoding.");
        return encoded;
    }

    private static bool IsEncodedExactKey(string value) =>
        value.Length == EncodedKeyPrefix.Length + 43 &&
        value.StartsWith(EncodedKeyPrefix, StringComparison.Ordinal) &&
        value.AsSpan(EncodedKeyPrefix.Length).IndexOfAnyExcept(
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_".AsSpan()) < 0;

    private static string? BoundOptionalExactKey(string? value, int maximum) =>
        value is null ? null : BoundExactKey(value, maximum);

    private static string? BoundProjection(string? value, int maximum)
    {
        if (value is null) return null;
        if (value.Contains('\0')) value = value.Replace("\0", "", StringComparison.Ordinal);
        return value.EnumerateRunes().Count() <= maximum ? value : TakeRunes(value, maximum);
    }

    private static string TakeRunes(string value, int maximum)
    {
        var result = new StringBuilder(Math.Min(value.Length, Math.Max(0, maximum)));
        foreach (var rune in value.EnumerateRunes())
        {
            if (maximum-- <= 0) break;
            result.Append(rune);
        }
        return result.ToString();
    }
}
