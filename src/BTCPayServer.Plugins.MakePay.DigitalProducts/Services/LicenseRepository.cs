#nullable enable
using System.Collections.Concurrent;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Services;
using BTCPayServer.Plugins.MakePay.LicenseManager.Models;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.MakePay.LicenseManager.Services;

public sealed class LicenseRepository(
    StoreRepository stores,
    DigitalRecordStore records,
    DynamicRecordMigrationService migrations)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<LicenseManagerSettings> GetSettings(string storeId) =>
        await stores.GetSettingAsync<LicenseManagerSettings>(storeId, LicenseManagerModule.SettingsKey) ?? new();

    public Task SaveSettings(string storeId, LicenseManagerSettings value) =>
        stores.UpdateSetting(storeId, LicenseManagerModule.SettingsKey, value);

    public async Task<IReadOnlyList<LicenseProduct>> GetProducts(string storeId) =>
        (await stores.GetSettingAsync<LicenseProductCollection>(storeId, LicenseManagerModule.ProductsKey) ?? new())
        .Products.OrderBy(product => product.Name).ToList();

    public async Task<LicenseProduct?> GetProduct(string storeId, string idOrSlug) =>
        (await GetProducts(storeId)).FirstOrDefault(product =>
            product.Id.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase) ||
            product.Slug.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase));

    public async Task SaveProduct(string storeId, LicenseProduct product) =>
        await MutateProducts(storeId, value =>
        {
            if (value.Products.Any(existing => existing.Id != product.Id && existing.Slug.Equals(product.Slug, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Product slug is already in use.");
            var index = value.Products.FindIndex(existing => existing.Id == product.Id);
            product.UpdatedAt = DateTimeOffset.UtcNow;
            if (index < 0) value.Products.Add(product); else value.Products[index] = product;
        });

    /// <summary>A bounded compatibility page. Interactive callers should use a buyer or explicit page query.</summary>
    public async Task<IReadOnlyList<ManagedLicense>> GetLicenses(string storeId, int take = 500)
    {
        await EnsureLicenses(storeId);
        return await records.List<ManagedLicense>(storeId, DigitalRecordKind.ManagedLicense, take: take);
    }

    public async Task<IReadOnlyList<ManagedLicense>> GetLicensesByBuyer(string storeId, string normalizedEmail, int take = 500)
    {
        await EnsureLicenses(storeId);
        return await records.ListByBuyer<ManagedLicense>(storeId, DigitalRecordKind.ManagedLicense, normalizedEmail, take);
    }

    public async Task<IReadOnlyList<ManagedLicense>> GetLicensesByIds(string storeId, IEnumerable<string> ids)
    {
        await EnsureLicenses(storeId);
        return await records.ListByIds<ManagedLicense>(storeId, DigitalRecordKind.ManagedLicense, ids);
    }

    public async Task<ManagedLicense?> GetLicense(string storeId, string id)
    {
        await EnsureLicenses(storeId);
        return await records.Get<ManagedLicense>(storeId, DigitalRecordKind.ManagedLicense, id);
    }

    public async Task<ManagedLicense?> FindByKeyHash(string storeId, string keyHash)
    {
        await EnsureLicenses(storeId);
        return await records.FindByLookup<ManagedLicense>(storeId, DigitalRecordKind.ManagedLicense, keyHash);
    }

    public async Task SaveLicense(string storeId, ManagedLicense license)
    {
        await EnsureLicenses(storeId);
        await records.Save(storeId, DigitalRecordKind.ManagedLicense, license.Id, license, Metadata(license));
    }

    public async Task<ManagedLicense?> UpdateLicense(string storeId, string id, Func<ManagedLicense, bool> update)
    {
        await EnsureLicenses(storeId);
        return await records.Update(storeId, DigitalRecordKind.ManagedLicense, id, update, Metadata);
    }

    public async Task<IReadOnlyList<LicenseOrder>> GetOrders(string storeId, int take = 500)
    {
        await EnsureOrders(storeId);
        return await records.List<LicenseOrder>(storeId, DigitalRecordKind.LicenseOrder, take: take);
    }

    public async Task<IReadOnlyList<LicenseOrder>> GetOrdersByIds(string storeId, IEnumerable<string> ids)
    {
        await EnsureOrders(storeId);
        return await records.ListByIds<LicenseOrder>(storeId, DigitalRecordKind.LicenseOrder, ids);
    }

    public async Task<LicenseOrder?> GetOrder(string storeId, string id)
    {
        await EnsureOrders(storeId);
        return await records.Get<LicenseOrder>(storeId, DigitalRecordKind.LicenseOrder, id);
    }

    public async Task SaveOrder(string storeId, LicenseOrder order)
    {
        await EnsureOrders(storeId);
        await records.Save(storeId, DigitalRecordKind.LicenseOrder, order.Id, order, Metadata(order));
    }

    public async Task DeleteOrder(string storeId, string id)
    {
        await EnsureOrders(storeId);
        await records.Delete(storeId, DigitalRecordKind.LicenseOrder, id);
    }

    private async Task EnsureLicenses(string storeId) =>
        await migrations.Ensure(
            storeId,
            DigitalRecordKind.ManagedLicense,
            async () => (IReadOnlyCollection<ManagedLicense>)(await stores.GetSettingAsync<ManagedLicenseCollection>(storeId, LicenseManagerModule.LicensesKey) ?? new()).Licenses.Values.ToList(),
            value => value.Id,
            Metadata,
            () => stores.UpdateSetting(storeId, LicenseManagerModule.LicensesKey, new ManagedLicenseCollection()));

    private async Task EnsureOrders(string storeId) =>
        await migrations.Ensure(
            storeId,
            DigitalRecordKind.LicenseOrder,
            async () => (IReadOnlyCollection<LicenseOrder>)(await stores.GetSettingAsync<LicenseOrderCollection>(storeId, LicenseManagerModule.OrdersKey) ?? new()).Orders.Values.ToList(),
            value => value.Id,
            Metadata,
            () => stores.UpdateSetting(storeId, LicenseManagerModule.OrdersKey, new LicenseOrderCollection()));

    private static DigitalRecordMetadata Metadata(ManagedLicense value) => new(
        value.IssuedAt,
        value.CustomerEmail,
        value.InvoiceId,
        value.KeyHash,
        value.ProductId,
        value.Status.ToString(),
        value.ProductId,
        value.Activations.Count,
        string.Join(' ', new[]
        {
            value.Id, value.OrderId, value.CheckoutId, value.InvoiceId, value.CustomerEmail,
            value.ProductId, value.Status.ToString(), value.KeyHash
        }.Where(item => !string.IsNullOrWhiteSpace(item))));

    private static DigitalRecordMetadata Metadata(LicenseOrder value) => new(
        value.CreatedAt,
        value.BuyerEmail,
        value.InvoiceId,
        ProductId: value.ProductId,
        Status: value.Status.ToString(),
        DisplayName: value.ProductId,
        SearchText: string.Join(' ', new[]
        {
            value.Id, value.CheckoutId, value.InvoiceId, value.LicenseId, value.BuyerEmail,
            value.ProductId, value.Status.ToString()
        }.Where(item => !string.IsNullOrWhiteSpace(item))));

    private async Task MutateProducts(string storeId, Action<LicenseProductCollection> update)
    {
        var gate = _locks.GetOrAdd($"{storeId}:{LicenseManagerModule.ProductsKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var value = await stores.GetSettingAsync<LicenseProductCollection>(storeId, LicenseManagerModule.ProductsKey) ?? new();
            update(value);
            await stores.UpdateSetting(storeId, LicenseManagerModule.ProductsKey, value);
        }
        finally
        {
            gate.Release();
        }
    }
}
