#nullable enable
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Data;

public sealed class DynamicRecordMigrationService(
    IDbContextFactory<DigitalProductsDbContext> contexts,
    DigitalRecordStore records)
{
    private const string LockNamespace = "MakePay.DigitalProducts.DynamicRecordsMigration";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _completed = new(StringComparer.OrdinalIgnoreCase);

    public async Task Ensure<T>(
        string storeId,
        DigitalRecordKind kind,
        Func<Task<IReadOnlyCollection<T>>> loadLegacy,
        Func<T, string> id,
        Func<T, DigitalRecordMetadata> metadata,
        Func<Task> clearLegacy)
    {
        var completionKey = $"{storeId}:{kind}";
        if (_completed.ContainsKey(completionKey)) return;
        // Serialize first use inside one process before taking the database lock.
        var gate = _locks.GetOrAdd(storeId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_completed.ContainsKey(completionKey)) return;

            // The in-process gate is only an optimization. The advisory lock is
            // the cross-node serialization boundary and must be acquired before
            // reading a legacy snapshot. One key is used for every kind in a
            // store so all migration work for that store is serialized.
            await using var strategyContext = await contexts.CreateDbContextAsync();
            var strategy = strategyContext.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var lockContext = await contexts.CreateDbContextAsync();
                await using var transaction = await lockContext.Database.BeginTransactionAsync();
                var lockKey = $"{LockNamespace}:{storeId}";
                await lockContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     SELECT pg_catalog.pg_advisory_xact_lock(
                         pg_catalog.hashtextextended({lockKey}, 0::bigint));
                     """);

                var legacy = await loadLegacy();
                foreach (var value in legacy)
                    await records.InsertIfAbsent(
                        storeId,
                        kind,
                        id(value),
                        value,
                        metadata(value));

                // Legacy collection emptiness is the durable completion
                // signal. If any insert or clear fails, the process cache is
                // not set and the insert-only replay safely retries.
                if (legacy.Count > 0)
                    await clearLegacy();

                await transaction.CommitAsync();
            });

            _completed[completionKey] = 0;
        }
        finally
        {
            gate.Release();
        }
    }
}
