using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class DiscoveryTargetsTests
{
    [Fact]
    public void PrivateAndLoopback_AreKept()
    {
        var result = DiscoveryTargets.NormalizeKnownHosts(
            new[] { "192.168.1.50", "192.168.1.10", "172.16.0.5", "127.0.0.1" });
        Assert.Equal(
            new[] { "192.168.1.50", "192.168.1.10", "172.16.0.5", "127.0.0.1" },
            result);
    }

    [Fact]
    public void PublicHostnameAndGarbage_AreDropped()
    {
        var result = DiscoveryTargets.NormalizeKnownHosts(
            new string?[]
            {
                "8.8.8.8", "100.64.0.10", "mac.local", "", null, "999.1.1.1",
            });
        Assert.Empty(result);
    }

    [Fact]
    public void DuplicatesAndWhitespace_AreNormalized()
    {
        var result = DiscoveryTargets.NormalizeKnownHosts(
            new[] { " 192.168.1.50 ", "192.168.1.50" });
        Assert.Equal(new[] { "192.168.1.50" }, result);
    }

    [Fact]
    public void NullCandidates_ReturnEmpty()
    {
        Assert.Empty(DiscoveryTargets.NormalizeKnownHosts(null));
    }
}
