using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class ReconnectBackoffPolicyTests
{
    [Fact]
    public void DefaultPolicy_GrowsExponentiallyAndCapsAtMax()
    {
        var policy = ReconnectBackoffPolicy.Default;

        // randomUnit = 0.5 => exact zero-jitter midpoint
        Assert.Equal(TimeSpan.FromSeconds(3.5), policy.GetDelay(0, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(7.0), policy.GetDelay(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(14.0), policy.GetDelay(2, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(28.0), policy.GetDelay(3, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30.0), policy.GetDelay(4, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(30.0), policy.GetDelay(10, 0.5));
    }

    [Fact]
    public void JitterBounds_StayWithinRatioAndMaxDelay()
    {
        var policy = new ReconnectBackoffPolicy(
            initialDelay: TimeSpan.FromSeconds(4),
            maxDelay: TimeSpan.FromSeconds(30),
            multiplier: 2.0,
            jitterRatio: 0.25);

        Assert.Equal(TimeSpan.FromSeconds(3.0), policy.GetDelay(0, 0.0));
        Assert.Equal(TimeSpan.FromSeconds(5.0), policy.GetDelay(0, 1.0));
        // Even with maximum positive jitter, delay never exceeds MaxDelay.
        Assert.Equal(TimeSpan.FromSeconds(30.0), policy.GetDelay(5, 1.0));
    }

    [Fact]
    public void InvalidArguments_ThrowArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectBackoffPolicy(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(10)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectBackoffPolicy(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectBackoffPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), multiplier: 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectBackoffPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), jitterRatio: 0.9));
    }
}
