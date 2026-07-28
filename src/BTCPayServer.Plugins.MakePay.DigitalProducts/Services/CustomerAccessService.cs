#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Models;
using BTCPayServer.Plugins.MakePay.LicenseManager.Models;
using Microsoft.AspNetCore.DataProtection;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Services;

public sealed class CustomerAccessService(IDataProtectionProvider protection)
{
    public const int MaxEmailLength = 320;
    public const int LoginCodeLength = 6;
    public const int MaxLoginAttempts = 6;

    private readonly IDataProtector _session = protection.CreateProtector("MakePay.DigitalProducts.CustomerSession.v1");
    private readonly IDataProtector _checkout = protection.CreateProtector("MakePay.DigitalProducts.CheckoutAccess.v1");
    private readonly IDataProtector _loginCode = protection.CreateProtector("MakePay.DigitalProducts.LoginCode.v1");

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    public (CustomerLoginChallenge Challenge, string Code) CreateChallenge(string email, int minutes)
    {
        var challenge = new CustomerLoginChallenge
        {
            NormalizedEmail = NormalizeEmail(email),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(minutes)
        };
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString($"D{LoginCodeLength}");
        challenge.ProtectedCode = _loginCode.Protect(LoginCodePayload(challenge.Id, challenge.NormalizedEmail, code));
        return (challenge, code);
    }

    public bool Verify(CustomerLoginChallenge challenge, string code)
    {
        if (!CanVerify(challenge, DateTimeOffset.UtcNow)) return false;
        try
        {
            var actual = _loginCode.Unprotect(challenge.ProtectedCode);
            return FixedTimeEquals(actual, LoginCodePayload(challenge.Id, challenge.NormalizedEmail, code.Trim()));
        }
        catch { return false; }
    }

    public static bool CanVerify(CustomerLoginChallenge challenge, DateTimeOffset now) =>
        challenge.ConsumedAt is null &&
        challenge.ExpiresAt > now &&
        challenge.Attempts < MaxLoginAttempts &&
        !string.IsNullOrWhiteSpace(challenge.ProtectedCode);

    public string CreateSession(string storeId, string email, int hours) =>
        _session.Protect(JsonSerializer.Serialize(new CustomerSession(storeId, NormalizeEmail(email), DateTimeOffset.UtcNow.AddHours(hours))));

    public string? ReadSession(string? protectedSession, string storeId)
    {
        if (string.IsNullOrWhiteSpace(protectedSession)) return null;
        try
        {
            var session = JsonSerializer.Deserialize<CustomerSession>(_session.Unprotect(protectedSession));
            return session is not null && session.StoreId == storeId && session.ExpiresAt > DateTimeOffset.UtcNow
                ? session.Email
                : null;
        }
        catch { return null; }
    }

    public string CreateCheckoutAccess(DigitalCheckout checkout)
    {
        var token = CreatePublicAccessToken(out var hash, out var protectedToken);
        checkout.PublicAccessTokenHash = hash;
        checkout.ProtectedPublicAccessToken = protectedToken;
        return token;
    }

    public string CreateOrderAccess(DigitalOrder order)
    {
        var token = CreatePublicAccessToken(out var hash, out var protectedToken);
        order.PublicAccessTokenHash = hash;
        order.ProtectedPublicAccessToken = protectedToken;
        return token;
    }

    public string CreateOrderAccess(LicenseOrder order)
    {
        var token = CreatePublicAccessToken(out var hash, out var protectedToken);
        order.PublicAccessTokenHash = hash;
        order.ProtectedPublicAccessToken = protectedToken;
        return token;
    }

    public string? RecoverCheckoutAccess(DigitalCheckout checkout)
        => RecoverPublicAccess(checkout.ProtectedPublicAccessToken);

    public string? RecoverOrderAccess(DigitalOrder order) =>
        RecoverPublicAccess(order.ProtectedPublicAccessToken);

    public string? RecoverOrderAccess(LicenseOrder order) =>
        RecoverPublicAccess(order.ProtectedPublicAccessToken);

    public bool CanAccess(DigitalCheckout checkout, string? token, string? sessionEmail = null)
        => CanAccess(checkout.BuyerEmail, checkout.PublicAccessTokenHash, token, sessionEmail);

    public bool CanAccess(DigitalOrder order, string? token, string? sessionEmail = null)
        => CanAccess(order.BuyerEmail, order.PublicAccessTokenHash, token, sessionEmail);

    public bool CanAccess(LicenseOrder order, string? token, string? sessionEmail = null)
        => CanAccess(order.BuyerEmail, order.PublicAccessTokenHash, token, sessionEmail);

    public static string SessionCookieName(string storeId) =>
        $"mpdp-customer-{storeId[..Math.Min(16, storeId.Length)]}";

    private string CreatePublicAccessToken(out string hash, out string protectedToken)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        hash = DownloadTokenService.Hash(token);
        protectedToken = _checkout.Protect(token);
        return token;
    }

    private string? RecoverPublicAccess(string? protectedToken)
    {
        if (string.IsNullOrWhiteSpace(protectedToken)) return null;
        try { return _checkout.Unprotect(protectedToken); }
        catch { return null; }
    }

    private static bool CanAccess(string buyerEmail, string? expectedHash, string? token, string? sessionEmail)
    {
        if (!string.IsNullOrWhiteSpace(sessionEmail) && NormalizeEmail(sessionEmail) == NormalizeEmail(buyerEmail)) return true;
        return !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(expectedHash) &&
               FixedTimeEquals(expectedHash, DownloadTokenService.Hash(token));
    }

    private static string LoginCodePayload(string challengeId, string email, string code) => $"{challengeId}\n{email}\n{code}";

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private sealed record CustomerSession(string StoreId, string Email, DateTimeOffset ExpiresAt);
}
