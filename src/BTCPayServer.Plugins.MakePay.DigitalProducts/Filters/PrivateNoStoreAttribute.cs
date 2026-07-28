#nullable enable
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Filters;

[AttributeUsage(AttributeTargets.Method)]
public sealed class PrivateNoStoreAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(
        ResourceExecutingContext context,
        ResourceExecutionDelegate next)
    {
        context.HttpContext.Response.OnStarting(static state =>
        {
            var response = (HttpResponse)state;
            response.Headers.CacheControl = "private,no-store";
            return Task.CompletedTask;
        }, context.HttpContext.Response);

        await next();
    }
}
