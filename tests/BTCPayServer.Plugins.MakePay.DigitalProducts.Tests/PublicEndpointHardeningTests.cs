#nullable enable
using System.Net;
using System.Reflection;
using BTCPayServer;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Controllers;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Filters;
using BTCPayServer.Plugins.MakePay.DigitalProducts.Services;
using BTCPayServer.Plugins.MakePay.LicenseManager.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using NicolasDorier.RateLimits;
using Xunit;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public sealed class PublicEndpointHardeningTests
{
    [Fact]
    public void Login_inputs_are_bounded_before_normalization_or_display()
    {
        Assert.True(DigitalDownloadsPublicControllerBase.IsValidLoginEmail("buyer@example.com"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginEmail(
            new string('a', CustomerAccessService.MaxEmailLength + 1)));
        Assert.Equal("", DigitalDownloadsPublicControllerBase.LoginEmailForDisplay(
            new string('a', CustomerAccessService.MaxEmailLength + 1)));

        Assert.True(DigitalDownloadsPublicControllerBase.IsValidLoginCode("012345"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginCode("12345"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginCode("1234567"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginCode(" 12345"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginCode("１２３４５６"));
        Assert.False(DigitalDownloadsPublicControllerBase.IsValidLoginCode(new string('1', 1_000_000)));

        var loginView = File.ReadAllText(CustomDomainGuideTests.RepositoryFile(
            "src",
            "BTCPayServer.Plugins.MakePay.DigitalProducts",
            "Views",
            "DigitalDownloads",
            "Public",
            "Login.cshtml"));
        Assert.Equal(2, Count(loginView, "type=\"email\""));
        Assert.Equal(2, Count(loginView, "maxlength=\"320\""));
    }

    [Fact]
    public async Task Verification_throttle_short_circuits_before_store_or_challenge_access()
    {
        var policy = new LoginCodeRateLimitService(new RateLimitService());
        const string storeId = "store-a";
        const string remoteAddress = "203.0.113.55";
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.True(await policy.AllowVerification(
                storeId,
                $"rotated-{attempt}@example.com",
                remoteAddress,
                CancellationToken.None));

        var controller = new DigitalDownloadsPublicController(
            null!, null!, null!, null!, null!, null!, null!, policy,
            null!, null!, null!, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse(remoteAddress);

        var result = await controller.VerifyLoginCode(
            storeId,
            "buyer@example.com",
            "123456",
            null,
            CancellationToken.None);

        var status = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status.StatusCode);
        Assert.Equal("60", controller.Response.Headers.RetryAfter);
    }

    [Fact]
    public async Task Legacy_license_purchase_throttle_precedes_every_side_effect()
    {
        var rateLimits = new RateLimitService();
        rateLimits.SetZone($"zone={ZoneLimits.PublicInvoices} rate=1r/d burst=1 nodelay");
        const string storeId = "store-a";
        const string remoteAddress = "198.51.100.20";
        Assert.True(await rateLimits.Throttle(
            ZoneLimits.PublicInvoices,
            LicenseStorefrontController.PurchaseRateLimitKey(storeId, remoteAddress),
            CancellationToken.None));

        var controller = new LicenseStorefrontController(
            null!, null!, null!, null!, null!, rateLimits)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse(remoteAddress);

        var result = await controller.Buy(
            storeId,
            "product-a",
            "buyer@example.com",
            CancellationToken.None);

        var status = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status.StatusCode);
        Assert.Equal("60", controller.Response.Headers.RetryAfter);
    }

    [Fact]
    public async Task Legacy_license_purchase_budget_isolated_by_store_and_client()
    {
        var rateLimits = new RateLimitService();
        rateLimits.SetZone($"zone={ZoneLimits.PublicInvoices} rate=1r/d burst=2 nodelay");
        var first = LicenseStorefrontController.PurchaseRateLimitKey("store-a", "198.51.100.10");

        Assert.True(await rateLimits.Throttle(ZoneLimits.PublicInvoices, first, CancellationToken.None));
        Assert.True(await rateLimits.Throttle(ZoneLimits.PublicInvoices, first, CancellationToken.None));
        Assert.False(await rateLimits.Throttle(ZoneLimits.PublicInvoices, first, CancellationToken.None));
        Assert.True(await rateLimits.Throttle(
            ZoneLimits.PublicInvoices,
            LicenseStorefrontController.PurchaseRateLimitKey("store-a", "198.51.100.11"),
            CancellationToken.None));
        Assert.True(await rateLimits.Throttle(
            ZoneLimits.PublicInvoices,
            LicenseStorefrontController.PurchaseRateLimitKey("store-b", "198.51.100.10"),
            CancellationToken.None));
    }

    [Fact]
    public async Task Private_no_store_filter_wins_over_later_cache_writes()
    {
        var httpContext = new DefaultHttpContext();
        var responseFeature = new StartingResponseFeature();
        httpContext.Features.Set<IHttpResponseFeature>(responseFeature);
        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor());
        var filters = new List<IFilterMetadata>();
        var executing = new ResourceExecutingContext(actionContext, filters, []);
        var filter = new PrivateNoStoreAttribute();

        await filter.OnResourceExecutionAsync(executing, () =>
        {
            httpContext.Response.OnStarting(() =>
            {
                httpContext.Response.Headers.CacheControl = "no-cache,no-store";
                return Task.CompletedTask;
            });
            return Task.FromResult(new ResourceExecutedContext(actionContext, filters));
        });
        await responseFeature.FireStarting();

        Assert.Equal("private,no-store", httpContext.Response.Headers.CacheControl);
    }

    [Fact]
    public void Every_secret_bearing_customer_action_is_private_no_store()
    {
        foreach (var action in new[]
                 {
                     nameof(DigitalDownloadsPublicControllerBase.Checkout),
                     nameof(DigitalDownloadsPublicControllerBase.Payment),
                     nameof(DigitalDownloadsPublicControllerBase.CheckoutStatus),
                     nameof(DigitalDownloadsPublicControllerBase.Purchase),
                     nameof(DigitalDownloadsPublicControllerBase.Account),
                     nameof(DigitalDownloadsPublicControllerBase.Order),
                     nameof(DigitalDownloadsPublicControllerBase.Download),
                     nameof(DigitalDownloadsPublicControllerBase.Stream)
                 })
        {
            var method = typeof(DigitalDownloadsPublicControllerBase).GetMethod(action);
            Assert.NotNull(method);
            Assert.NotNull(method.GetCustomAttribute<PrivateNoStoreAttribute>());
        }

        Assert.NotNull(typeof(LicenseStorefrontController)
            .GetMethod(nameof(LicenseStorefrontController.Order))!
            .GetCustomAttribute<PrivateNoStoreAttribute>());
        Assert.Null(typeof(DigitalDownloadsPublicControllerBase)
            .GetMethod(nameof(DigitalDownloadsPublicControllerBase.HeroAsset))!
            .GetCustomAttribute<PrivateNoStoreAttribute>());
        Assert.Null(typeof(DigitalDownloadsPublicControllerBase)
            .GetMethod(nameof(DigitalDownloadsPublicControllerBase.ProductPreview))!
            .GetCustomAttribute<PrivateNoStoreAttribute>());
    }

    private static int Count(string value, string needle) =>
        value.Split(needle, StringSplitOptions.None).Length - 1;

    private sealed class StartingResponseFeature : IHttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _starting = new();

        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state) =>
            _starting.Push((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state)
        {
        }

        public async Task FireStarting()
        {
            while (_starting.TryPop(out var callback))
                await callback.Callback(callback.State);
            HasStarted = true;
        }
    }
}
