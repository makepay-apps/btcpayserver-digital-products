using BTCPayServer.Plugins.MakePay.DigitalProducts.Services;
using Xunit;
using System.Net;
using System.Net.Sockets;

namespace BTCPayServer.Plugins.MakePay.DigitalProducts.Tests;

public class DownloadTokenTests
{
    [Fact]
    public void HashIsStableAndCaseIndependentHex()
    {
        var first = DownloadTokenService.Hash("token-value");
        var second = DownloadTokenService.Hash("token-value");
        Assert.Equal(first, second);
        Assert.Equal(64, first.Length);
        Assert.Matches("^[0-9A-F]{64}$", first);
    }

    [Fact]
    public void HashChangesWhenTokenChanges()
    {
        Assert.NotEqual(DownloadTokenService.Hash("token-a"), DownloadTokenService.Hash("token-b"));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("169.254.170.2", false)]
    [InlineData("169.254.170.23", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("::ffff:168.63.129.16", false)]
    [InlineData("::168.63.129.16", false)]
    [InlineData("::ffff:0:168.63.129.16", false)]
    [InlineData("::ffff:0:8.8.8.8", false)]
    [InlineData("64:ff9b::a83f:8110", false)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("64:ff9b:1::a83f:8110", false)]
    [InlineData("2002:a83f:8110::", false)]
    [InlineData("100.100.100.200", false)]
    [InlineData("192.0.0.192", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fd20:ce::254", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("168.63.129.15", true)]
    [InlineData("168.63.129.17", true)]
    [InlineData("147.75.207.243", false)]
    [InlineData("147.75.207.242", true)]
    [InlineData("147.75.207.244", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void RemoteOriginAddressPolicy(string value, bool expected) => Assert.Equal(expected, ProductFileService.IsPublicAddress(IPAddress.Parse(value)));

    [Theory]
    [InlineData("Authorization", true)]
    [InlineData("X-Download-Token", true)]
    [InlineData("Host", false)]
    [InlineData("Bad Header", false)]
    public void RemoteHeaderPolicy(string value, bool expected) => Assert.Equal(expected, ProductFileService.IsSafeHeaderName(value));

    [Theory]
    [InlineData("metadata.platformequinix.com", true)]
    [InlineData("METADATA.PACKET.NET.", true)]
    [InlineData("files.example", false)]
    public void CloudMetadataHostPolicy(string value, bool expected) =>
        Assert.Equal(expected, ProductFileService.IsCloudMetadataHost(value));

    [Fact]
    public async Task Remote_connector_pins_the_validated_dns_answer()
    {
        var resolutions = 0;
        IPAddress? connectedAddress = null;
        var connector = new PublicNetworkConnector(
            (_, _) =>
            {
                resolutions++;
                return Task.FromResult(resolutions == 1
                    ? new[] { IPAddress.Parse("8.8.8.8") }
                    : new[] { IPAddress.Loopback });
            },
            (address, _, _) =>
            {
                connectedAddress = address;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        await using var stream = await connector.ConnectAsync(
            new DnsEndPoint("rebind.example", 443),
            CancellationToken.None);

        Assert.Equal(1, resolutions);
        Assert.Equal(IPAddress.Parse("8.8.8.8"), connectedAddress);
    }

    [Fact]
    public async Task Remote_connector_rejects_any_private_dns_answer_before_connecting()
    {
        var connected = false;
        var connector = new PublicNetworkConnector(
            (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("8.8.8.8"),
                IPAddress.Parse("169.254.169.254")
            }),
            (_, _, _) =>
            {
                connected = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await connector.ConnectAsync(new DnsEndPoint("mixed.example", 443), CancellationToken.None));
        Assert.False(connected);
    }

    [Fact]
    public async Task Remote_connector_rejects_azure_wireserver_before_connecting()
    {
        var connected = false;
        var connector = new PublicNetworkConnector(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("168.63.129.16") }),
            (_, _, _) =>
            {
                connected = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await connector.ConnectAsync(new DnsEndPoint("merchant-files.example", 80), CancellationToken.None));
        Assert.False(connected);
    }

    [Fact]
    public async Task Remote_connector_rejects_equinix_metadata_before_connecting()
    {
        var connected = false;
        var connector = new PublicNetworkConnector(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("147.75.207.243") }),
            (_, _, _) =>
            {
                connected = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await connector.ConnectAsync(new DnsEndPoint("merchant-files.example", 443), CancellationToken.None));
        Assert.False(connected);
    }

    [Fact]
    public async Task Safe_handler_rejects_a_private_origin_instead_of_routing_through_a_proxy()
    {
        var resolvedHosts = new List<string>();
        var connected = false;
        var connector = new PublicNetworkConnector(
            (host, _) =>
            {
                resolvedHosts.Add(host);
                return Task.FromResult(host == "private-origin.example"
                    ? new[] { IPAddress.Parse("169.254.169.254") }
                    : new[] { IPAddress.Parse("8.8.8.8") });
            },
            (_, _, _) =>
            {
                connected = true;
                return ValueTask.FromException<Stream>(new IOException("The private origin must not be connected."));
            });
        using var handler = ProductFileService.CreateSafeHttpHandler(connector);
        handler.Proxy = new WebProxy("http://proxy.example:3128");
        using var client = new HttpClient(handler, disposeHandler: false);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("http://private-origin.example/product"));

        Assert.False(handler.UseProxy);
        Assert.Equal(new[] { "private-origin.example" }, resolvedHosts);
        Assert.False(connected);
    }

    [Fact]
    public async Task Safe_handler_pins_a_public_origin_even_when_a_proxy_is_configured()
    {
        var resolvedHosts = new List<string>();
        IPAddress? connectedAddress = null;
        int? connectedPort = null;
        var connector = new PublicNetworkConnector(
            (host, _) =>
            {
                resolvedHosts.Add(host);
                return Task.FromResult(host == "public-origin.example"
                    ? new[] { IPAddress.Parse("8.8.8.8") }
                    : new[] { IPAddress.Parse("9.9.9.9") });
            },
            (address, port, _) =>
            {
                connectedAddress = address;
                connectedPort = port;
                return ValueTask.FromException<Stream>(new IOException("Stop after observing the pinned connection."));
            });
        using var handler = ProductFileService.CreateSafeHttpHandler(connector);
        handler.Proxy = new WebProxy("http://proxy.example:3128");
        using var client = new HttpClient(handler, disposeHandler: false);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("http://public-origin.example/product"));

        Assert.False(handler.UseProxy);
        Assert.Equal(new[] { "public-origin.example" }, resolvedHosts);
        Assert.Equal(IPAddress.Parse("8.8.8.8"), connectedAddress);
        Assert.Equal(80, connectedPort);
    }
}
