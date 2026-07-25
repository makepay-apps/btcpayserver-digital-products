#nullable enable
using System.Collections.Concurrent;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Data;

public sealed class DynamicRecordMigrationService(
    StoreRepository stores,
    DigitalRecordStore records)
{
    public const string StateKey = "MakePay.DigitalProducts.DynamicRecordsMigration";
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
        // Serialize all kind markers for a store so concurrent first-use migrations
        // cannot overwrite each other's completed-state update.
        var gate = _locks.GetOrAdd(storeId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_completed.ContainsKey(completionKey)) return;
            var state = await stores.GetSettingAsync<DynamicRecordMigrationState>(storeId, StateKey) ?? new();
            if (state.Completed.Contains(kind.ToString(), StringComparer.Ordinal))
            {
                _completed[completionKey] = 0;
                return;
            }

            foreach (var value in await loadLegacy())
                await records.Save(storeId, kind, id(value), value, metadata(value));

            // The database writes are idempotent. Clear the old blob only after all
            // rows are durable, then record completion so interrupted migrations retry.
            await clearLegacy();
            state.Completed.Add(kind.ToString());
            await stores.UpdateSetting(storeId, StateKey, state);
            _completed[completionKey] = 0;
        }
        finally
        {
            gate.Release();
        }
    }
}

public sealed class DynamicRecordMigrationState
{
    public List<string> Completed { get; set; } = [];
}
