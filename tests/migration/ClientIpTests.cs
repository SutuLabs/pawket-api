using System.Net;
using Microsoft.AspNetCore.Http;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

public class ClientIpTests
{
    [Fact]
    public void CloudflareAddressTakesPriorityOverLegacyHeaderAndProxyAddress()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.1");
        context.Request.Headers["CF-Connecting-IP"] = "2001:db8::10";
        context.Request.Headers["X-Real-IP"] = "198.51.100.2";

        Assert.Equal("2001:db8::10", context.GetRealIp());
    }

    [Fact]
    public void InvalidForwardedAddressFallsBackToConnectionAddress()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.1");
        context.Request.Headers["CF-Connecting-IP"] = "198.51.100.1, 198.51.100.2";
        context.Request.Headers["X-Real-IP"] = "not-an-ip";

        Assert.Equal("172.18.0.1", context.GetRealIp());
    }
}
