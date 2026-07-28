#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Services;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class LoginChallengePersistenceTests
{
    [Fact]
    public async Task Terminal_challenges_never_trigger_persistent_writes()
    {
        foreach (var terminal in new[]
                 {
                     Challenge(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1)),
                     Challenge(attempts: CustomerAccessService.MaxLoginAttempts),
                     Challenge(consumedAt: DateTimeOffset.UtcNow),
                     Challenge(protectedCode: "")
                 })
        {
            var stores = new RecordingStoreRepository();
            stores.Seed(new CustomerLoginChallengeCollection
            {
                Challenges = { [terminal.Id] = terminal }
            });
            var repository = new DigitalDownloadsRepository(stores, null!, null!);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var updated = await repository.UpdateLatestLoginChallenge(
                    "store-a",
                    "buyer@example.com",
                    _ => throw new InvalidOperationException("A terminal challenge must not be mutated."));
                Assert.Null(updated);
            }

            Assert.Equal(0, stores.UpdateCount);
        }
    }

    [Fact]
    public async Task A_newer_terminal_challenge_cannot_resurrect_or_rewrite_an_older_code()
    {
        var active = Challenge(createdAt: DateTimeOffset.UtcNow.AddMinutes(-2));
        var terminal = Challenge(
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            attempts: CustomerAccessService.MaxLoginAttempts);
        var stores = new RecordingStoreRepository();
        stores.Seed(new CustomerLoginChallengeCollection
        {
            Challenges =
            {
                [active.Id] = active,
                [terminal.Id] = terminal
            }
        });
        var repository = new DigitalDownloadsRepository(stores, null!, null!);

        var updated = await repository.UpdateLatestLoginChallenge(
            "store-a",
            "buyer@example.com",
            _ => throw new InvalidOperationException("A superseded challenge must not be mutated."));

        Assert.Null(updated);
        Assert.Equal(0, stores.UpdateCount);
    }

    [Fact]
    public async Task Last_failed_attempt_writes_once_and_later_attempts_write_nothing()
    {
        var challenge = Challenge(attempts: CustomerAccessService.MaxLoginAttempts - 1);
        var stores = new RecordingStoreRepository();
        stores.Seed(new CustomerLoginChallengeCollection
        {
            Challenges = { [challenge.Id] = challenge }
        });
        var repository = new DigitalDownloadsRepository(stores, null!, null!);

        var lastAttempt = await repository.UpdateLatestLoginChallenge(
            "store-a",
            "buyer@example.com",
            current =>
            {
                current.Attempts++;
                return true;
            });
        var afterTerminal = await repository.UpdateLatestLoginChallenge(
            "store-a",
            "buyer@example.com",
            _ => throw new InvalidOperationException("An exhausted challenge must not be mutated."));

        Assert.NotNull(lastAttempt);
        Assert.Equal(CustomerAccessService.MaxLoginAttempts, lastAttempt.Attempts);
        Assert.Null(afterTerminal);
        Assert.Equal(1, stores.UpdateCount);
    }

    [Fact]
    public async Task Concurrent_verifications_cannot_rewrite_a_consumed_challenge()
    {
        var challenge = Challenge();
        var stores = new RecordingStoreRepository();
        stores.Seed(new CustomerLoginChallengeCollection
        {
            Challenges = { [challenge.Id] = challenge }
        });
        var repository = new DigitalDownloadsRepository(stores, null!, null!);
        var callbacks = 0;

        async Task<CustomerLoginChallenge?> Consume() =>
            await repository.UpdateLatestLoginChallenge(
                "store-a",
                "buyer@example.com",
                current =>
                {
                    Interlocked.Increment(ref callbacks);
                    current.ConsumedAt = DateTimeOffset.UtcNow;
                    return true;
                });

        var results = await Task.WhenAll(Consume(), Consume());

        Assert.Single(results, result => result is not null);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, stores.UpdateCount);
    }

    private static CustomerLoginChallenge Challenge(
        DateTimeOffset? createdAt = null,
        DateTimeOffset? expiresAt = null,
        int attempts = 0,
        DateTimeOffset? consumedAt = null,
        string protectedCode = "protected") =>
        new()
        {
            NormalizedEmail = "buyer@example.com",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10),
            Attempts = attempts,
            ConsumedAt = consumedAt,
            ProtectedCode = protectedCode
        };

    private sealed class RecordingStoreRepository : IStoreRepository
    {
        private readonly Dictionary<(string StoreId, string Name), object> _settings = new();

        public int UpdateCount { get; private set; }

        public void Seed<T>(T value) where T : class =>
            _settings[("store-a", DigitalProductsPlugin.LoginChallengesKey)] = value;

        public Task<T?> GetSettingAsync<T>(string storeId, string name) where T : class =>
            Task.FromResult(_settings.TryGetValue((storeId, name), out var value) ? (T)value : null);

        public Task<Dictionary<string, T?>> GetSettingsAsync<T>(string name) where T : class =>
            Task.FromResult(new Dictionary<string, T?>());

        public Task UpdateSetting<T>(string storeId, string name, T obj) where T : class
        {
            UpdateCount++;
            _settings[(storeId, name)] = obj;
            return Task.CompletedTask;
        }
    }
}
