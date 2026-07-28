#nullable enable
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Services;

public sealed class LoginCodeRateLimitService
{
    internal const string IpZone = "makepay-dp-login-code-ip";
    internal const string StoreZone = "makepay-dp-login-code-store";
    internal const string RecipientZone = "makepay-dp-login-code-recipient";
    internal const string VerificationIpZone = "makepay-dp-login-verify-ip";
    internal const string VerificationStoreZone = "makepay-dp-login-verify-store";
    internal const string VerificationRecipientZone = "makepay-dp-login-verify-recipient";

    private readonly IRateLimitService _rateLimits;

    public LoginCodeRateLimitService(IRateLimitService rateLimits)
    {
        _rateLimits = rateLimits;
        // Each zone is deliberately independent. Rotating email addresses cannot
        // escape the IP or store budgets, and rotating IPs cannot flood one inbox.
        _rateLimits.SetZone($"zone={IpZone} rate=6r/min burst=6 nodelay");
        _rateLimits.SetZone($"zone={StoreZone} rate=60r/min burst=20 nodelay");
        _rateLimits.SetZone($"zone={RecipientZone} rate=3r/min burst=3 nodelay");
        _rateLimits.SetZone($"zone={VerificationIpZone} rate=30r/min burst=10 nodelay");
        _rateLimits.SetZone($"zone={VerificationStoreZone} rate=300r/min burst=100 nodelay");
        _rateLimits.SetZone($"zone={VerificationRecipientZone} rate=10r/min burst=6 nodelay");
    }

    public async Task<bool> Allow(
        string storeId,
        string normalizedEmail,
        string remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!await _rateLimits.Throttle(IpZone, remoteAddress, cancellationToken)) return false;
        if (!await _rateLimits.Throttle(StoreZone, storeId, cancellationToken)) return false;
        return await _rateLimits.Throttle(
            RecipientZone,
            $"{storeId}:{normalizedEmail}",
            cancellationToken);
    }

    public async Task<bool> AllowVerification(
        string storeId,
        string normalizedEmail,
        string remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!await _rateLimits.Throttle(VerificationIpZone, remoteAddress, cancellationToken)) return false;
        if (!await _rateLimits.Throttle(VerificationStoreZone, storeId, cancellationToken)) return false;
        return await _rateLimits.Throttle(
            VerificationRecipientZone,
            $"{storeId}:{normalizedEmail}",
            cancellationToken);
    }
}
