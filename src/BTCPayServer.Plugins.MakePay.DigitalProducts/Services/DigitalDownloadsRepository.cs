#nullable enable
using System.Collections.Concurrent;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Data;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Services;

public sealed class DigitalDownloadsRepository(
    IStoreRepository stores,
    DigitalRecordStore records,
    DynamicRecordMigrationService migrations)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<DigitalDownloadsSettings> GetSettings(string storeId)
    {
        var settings = await stores.GetSettingAsync<DigitalDownloadsSettings>(storeId, DigitalProductsPlugin.SettingsKey) ?? new();
        settings.StorefrontCategories ??= [];
        settings.HeroSlides ??= [];
        foreach (var category in settings.StorefrontCategories) category.ProductReferences ??= [];
        var changed = !settings.ShowMakePayPromotion ||
                      !string.Equals(settings.PromotionText, DigitalStorefrontBuilder.EnforcedPromotionText, StringComparison.Ordinal);
        if (!settings.MediaCategoryDefaultsApplied)
        {
            var existingIds = settings.StorefrontCategories.Select(category => category.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existingSlugs = settings.StorefrontCategories.Select(category => category.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var category in DigitalDownloadsSettings.DefaultCategories().Where(category => !existingIds.Contains(category.Id) && !existingSlugs.Contains(category.Slug)))
                settings.StorefrontCategories.Add(category);
            settings.MediaCategoryDefaultsApplied = true;
            changed = true;
        }
        DigitalStorefrontBuilder.EnforceMakePayAttribution(settings);
        if (changed) await stores.UpdateSetting(storeId, DigitalProductsPlugin.SettingsKey, settings);
        return settings;
    }

    public Task SaveSettings(string storeId, DigitalDownloadsSettings settings)
    {
        settings.MediaCategoryDefaultsApplied = true;
        DigitalStorefrontBuilder.EnforceMakePayAttribution(settings);
        return stores.UpdateSetting(storeId, DigitalProductsPlugin.SettingsKey, settings);
    }

    public async Task<IReadOnlyList<DigitalProduct>> GetProducts(string storeId)
    {
        var catalog = await stores.GetSettingAsync<DigitalCatalog>(storeId, DigitalProductsPlugin.CatalogKey) ?? new();
        catalog.Products ??= [];
        foreach (var product in catalog.Products) product.PreviewAssets ??= [];
        return catalog.Products.OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<DigitalProduct?> GetProduct(string storeId, string idOrSlug) =>
        (await GetProducts(storeId)).FirstOrDefault(product =>
            product.Id.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase) ||
            product.Slug.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase));

    public async Task SaveProduct(string storeId, DigitalProduct product)
    {
        await MutateCatalog(storeId, catalog =>
        {
            if (catalog.Products.Any(existing => existing.Id != product.Id && existing.Slug.Equals(product.Slug, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Product slug is already in use.");
            var index = catalog.Products.FindIndex(existing => existing.Id == product.Id);
            product.UpdatedAt = DateTimeOffset.UtcNow;
            if (index < 0) catalog.Products.Add(product); else catalog.Products[index] = product;
        });
    }

    public async Task DeleteProduct(string storeId, string productId) =>
        await MutateCatalog(storeId, catalog => catalog.Products.RemoveAll(product => product.Id == productId));

    /// <summary>A bounded compatibility page. Interactive callers should use a filtered page or buyer query.</summary>
    public async Task<IReadOnlyList<DigitalOrder>> GetOrders(string storeId)
    {
        await EnsureOrders(storeId);
        return await records.List<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, take: 1000);
    }

    public async Task<IReadOnlyList<DigitalOrder>> GetOrdersByBuyer(string storeId, string normalizedEmail, int take = 500)
    {
        await EnsureOrders(storeId);
        return await records.ListByBuyer<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, normalizedEmail, take);
    }

    public async Task<IReadOnlyList<DigitalOrder>> GetOrdersByIds(string storeId, IEnumerable<string> ids)
    {
        await EnsureOrders(storeId);
        return await records.ListByIds<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, ids);
    }

    public async Task<DigitalOrderPageViewModel> GetOrderPage(
        string storeId,
        IReadOnlyList<DigitalProduct> products,
        string? search,
        string? productId,
        string? status,
        int page,
        int pageSize)
    {
        await EnsureOrders(storeId);
        var selectedStatus = Enum.TryParse<DigitalOrderStatus>(status, true, out var parsedStatus) &&
                             Enum.IsDefined(parsedStatus)
            ? parsedStatus.ToString()
            : null;
        var result = await records.Page<DigitalOrder>(
            storeId,
            DigitalRecordKind.DigitalOrder,
            new DigitalRecordQuery(search, productId, selectedStatus, page, pageSize),
            value => new DigitalRecordProductOption(
                value.ProductId,
                value.ProductSnapshot?.Name ?? value.ProductId));
        var options = result.Products
            .Concat(products.Select(value => new DigitalRecordProductOption(value.Id, value.Name)))
            .GroupBy(value => value.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(value => new DigitalOrderProductFilterOption { Id = value.Id, Name = value.Name })
            .ToList();
        return new DigitalOrderPageViewModel
        {
            Items = result.Items,
            ProductOptions = options,
            PageSizeOptions = Array.AsReadOnly<int>([10, 25, 50, 100]),
            Search = search?.Trim() ?? "",
            ProductId = productId ?? "",
            Status = selectedStatus is null ? null : Enum.Parse<DigitalOrderStatus>(selectedStatus),
            Page = result.Page,
            PageSize = result.PageSize,
            TotalPages = Math.Max(1, (int)Math.Ceiling(result.FilteredCount / (double)result.PageSize)),
            FilteredCount = result.FilteredCount,
            TotalCount = result.TotalCount,
            PaidCount = result.PaidCount,
            DeliveryCount = result.NumericTotal > int.MaxValue ? int.MaxValue : (int)result.NumericTotal
        };
    }

    public async Task<bool> HasLegacyOrdersForProduct(string storeId, string productId)
    {
        await EnsureOrders(storeId);
        return await records.Any(storeId, DigitalRecordKind.DigitalOrder, productId, "legacy-no-snapshot");
    }

    public async Task<DigitalOrder?> GetOrder(string storeId, string orderId)
    {
        await EnsureOrders(storeId);
        return await records.Get<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, orderId);
    }

    public async Task<DigitalOrder?> FindOrderByInvoice(string storeId, string invoiceId)
    {
        await EnsureOrders(storeId);
        return await records.FindByInvoice<DigitalOrder>(storeId, DigitalRecordKind.DigitalOrder, invoiceId);
    }

    public async Task SaveOrder(string storeId, DigitalOrder order)
    {
        await EnsureOrders(storeId);
        await records.Save(storeId, DigitalRecordKind.DigitalOrder, order.Id, order, Metadata(order));
    }

    public async Task DeleteOrder(string storeId, string orderId)
    {
        await EnsureOrders(storeId);
        await records.Delete(storeId, DigitalRecordKind.DigitalOrder, orderId);
    }

    public async Task<DigitalOrder?> UpdateOrder(string storeId, string orderId, Func<DigitalOrder, bool> mutation)
    {
        await EnsureOrders(storeId);
        return await records.Update(storeId, DigitalRecordKind.DigitalOrder, orderId, mutation, Metadata);
    }

    public async Task<IReadOnlyList<DigitalCheckout>> GetCheckouts(string storeId)
    {
        await EnsureCheckouts(storeId);
        return await records.List<DigitalCheckout>(storeId, DigitalRecordKind.DigitalCheckout, take: 1000);
    }

    public async Task<IReadOnlyList<DigitalCheckout>> GetCheckoutsByBuyer(string storeId, string normalizedEmail, int take = 500)
    {
        await EnsureCheckouts(storeId);
        return await records.ListByBuyer<DigitalCheckout>(storeId, DigitalRecordKind.DigitalCheckout, normalizedEmail, take);
    }

    public async Task<DigitalCheckout?> GetCheckout(string storeId, string checkoutId)
    {
        await EnsureCheckouts(storeId);
        return await records.Get<DigitalCheckout>(storeId, DigitalRecordKind.DigitalCheckout, checkoutId);
    }

    public async Task SaveCheckout(string storeId, DigitalCheckout checkout)
    {
        await EnsureCheckouts(storeId);
        await records.Save(storeId, DigitalRecordKind.DigitalCheckout, checkout.Id, checkout, Metadata(checkout));
    }

    public async Task<DigitalCheckout?> UpdateCheckout(string storeId, string checkoutId, Func<DigitalCheckout, bool> mutation)
    {
        await EnsureCheckouts(storeId);
        return await records.Update(storeId, DigitalRecordKind.DigitalCheckout, checkoutId, mutation, Metadata);
    }

    public Task SaveLoginChallenge(string storeId, CustomerLoginChallenge challenge) =>
        Mutate(storeId, DigitalProductsPlugin.LoginChallengesKey, (CustomerLoginChallengeCollection value) =>
        {
            foreach (var stale in value.Challenges.Values.Where(item => item.ExpiresAt < DateTimeOffset.UtcNow.AddHours(-1)).Select(item => item.Id).ToList()) value.Challenges.Remove(stale);
            value.Challenges[challenge.Id] = challenge;
            foreach (var excess in value.Challenges.Values.OrderByDescending(item => item.CreatedAt).Skip(1000).Select(item => item.Id).ToList())
                value.Challenges.Remove(excess);
        });

    public async Task<CustomerLoginChallenge?> UpdateLatestLoginChallenge(
        string storeId,
        string normalizedEmail,
        Func<CustomerLoginChallenge, bool> mutation)
    {
        var gate = _locks.GetOrAdd(
            storeId + ":" + DigitalProductsPlugin.LoginChallengesKey,
            _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var value = await stores.GetSettingAsync<CustomerLoginChallengeCollection>(
                            storeId,
                            DigitalProductsPlugin.LoginChallengesKey) ??
                        new CustomerLoginChallengeCollection();
            var now = DateTimeOffset.UtcNow;
            var challenge = value.Challenges.Values
                .Where(item => item.NormalizedEmail == normalizedEmail)
                .OrderByDescending(item => item.CreatedAt)
                .FirstOrDefault();
            if (challenge is null ||
                !CustomerAccessService.CanVerify(challenge, now) ||
                !mutation(challenge))
                return null;
            await stores.UpdateSetting(storeId, DigitalProductsPlugin.LoginChallengesKey, value);
            return challenge;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsureOrders(string storeId) =>
        await migrations.Ensure(
            storeId,
            DigitalRecordKind.DigitalOrder,
            async () => (IReadOnlyCollection<DigitalOrder>)(await stores.GetSettingAsync<DigitalOrderCollection>(storeId, DigitalProductsPlugin.OrdersKey) ?? new()).Orders.Values.ToList(),
            value => value.Id,
            Metadata,
            () => stores.UpdateSetting(storeId, DigitalProductsPlugin.OrdersKey, new DigitalOrderCollection()));

    private async Task EnsureCheckouts(string storeId) =>
        await migrations.Ensure(
            storeId,
            DigitalRecordKind.DigitalCheckout,
            async () => (IReadOnlyCollection<DigitalCheckout>)(await stores.GetSettingAsync<DigitalCheckoutCollection>(storeId, DigitalProductsPlugin.CheckoutsKey) ?? new()).Checkouts.Values.ToList(),
            value => value.Id,
            Metadata,
            () => stores.UpdateSetting(storeId, DigitalProductsPlugin.CheckoutsKey, new DigitalCheckoutCollection()));

    private static DigitalRecordMetadata Metadata(DigitalOrder value) => new(
        value.CreatedAt,
        value.BuyerEmail,
        value.InvoiceId,
        value.ProductSnapshot is null ? "legacy-no-snapshot" : null,
        ProductId: value.ProductId,
        Status: value.Status.ToString(),
        DisplayName: value.ProductSnapshot?.Name,
        NumericValue: value.DownloadCount,
        SearchText: string.Join(' ', new[]
        {
            value.Id, value.CheckoutId, value.InvoiceId, value.BuyerEmail, value.ProductId,
            value.ProductSnapshot?.Id, value.ProductSnapshot?.Name
        }.Where(item => !string.IsNullOrWhiteSpace(item))));

    private static DigitalRecordMetadata Metadata(DigitalCheckout value) => new(
        value.CreatedAt,
        value.BuyerEmail,
        value.InvoiceId,
        Status: value.Status.ToString(),
        DisplayName: value.Lines.FirstOrDefault()?.Name,
        SearchText: string.Join(' ', new[]
        {
            value.Id, value.InvoiceId, value.BuyerEmail
        }.Concat(value.Lines.SelectMany(line => new[] { line.ProductId, line.Name }))));

    private async Task MutateCatalog(string storeId, Action<DigitalCatalog> mutation)
    {
        var gate = _locks.GetOrAdd(storeId + ":catalog", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var catalog = await stores.GetSettingAsync<DigitalCatalog>(storeId, DigitalProductsPlugin.CatalogKey) ?? new();
            mutation(catalog);
            await stores.UpdateSetting(storeId, DigitalProductsPlugin.CatalogKey, catalog);
        }
        finally { gate.Release(); }
    }

    private async Task Mutate<T>(string storeId, string key, Action<T> mutation) where T : class, new()
    {
        var gate = _locks.GetOrAdd(storeId + ":" + key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var value = await stores.GetSettingAsync<T>(storeId, key) ?? new();
            mutation(value);
            await stores.UpdateSetting(storeId, key, value);
        }
        finally { gate.Release(); }
    }
}
