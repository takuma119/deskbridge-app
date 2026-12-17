using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class ReconnectPolicyTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(20, 30)]
    public void DelayGrowsExponentiallyWithCap(int attempt, int expectedSeconds)
    {
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            ReconnectPolicy.DelayForAttempt(attempt));
    }

    [Fact]
    public void NonPositiveAttemptIsTreatedAsFirst()
    {
        Assert.Equal(
            TimeSpan.FromSeconds(1),
            ReconnectPolicy.DelayForAttempt(0));
    }
}
