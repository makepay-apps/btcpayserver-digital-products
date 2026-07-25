using BTCPayServer.Plugins.MakePay.DigitalProducts.Services;
using NicolasDorier.RateLimits;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class LoginCodeRateLimitTests
{
    [Fact]
    public async Task Rotating_recipients_cannot_bypass_the_global_ip_limit()
    {
        var policy = new LoginCodeRateLimitService(new RateLimitService());

        for (var attempt = 0; attempt < 6; attempt++)
            Assert.True(await policy.Allow("store-a", $"buyer-{attempt}@example.com", "203.0.113.10", CancellationToken.None));

        Assert.False(await policy.Allow("store-a", "rotated@example.com", "203.0.113.10", CancellationToken.None));
    }

    [Fact]
    public async Task Rotating_ips_and_stores_cannot_bypass_recipient_or_store_limits()
    {
        var recipientPolicy = new LoginCodeRateLimitService(new RateLimitService());
        for (var attempt = 0; attempt < 3; attempt++)
            Assert.True(await recipientPolicy.Allow("store-a", "buyer@example.com", $"203.0.113.{attempt + 1}", CancellationToken.None));
        Assert.False(await recipientPolicy.Allow("store-a", "buyer@example.com", "203.0.113.20", CancellationToken.None));

        var storePolicy = new LoginCodeRateLimitService(new RateLimitService());
        for (var attempt = 0; attempt < 20; attempt++)
            Assert.True(await storePolicy.Allow("store-a", $"buyer-{attempt}@example.com", $"198.51.100.{attempt + 1}", CancellationToken.None));
        Assert.False(await storePolicy.Allow("store-a", "overflow@example.com", "198.51.100.250", CancellationToken.None));
        Assert.True(await storePolicy.Allow("store-b", "buyer@example.com", "198.51.100.250", CancellationToken.None));
    }
}
