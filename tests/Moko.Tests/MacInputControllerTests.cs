using Moko.MacOS;
using Xunit;

namespace Moko.Tests;

public sealed class MacInputControllerTests
{
    [Theory]
    [InlineData(500, -500)]
    [InlineData(-300, 300)]
    [InlineData(0, 0)]
    public void Native_wheel_delta_is_opposite_to_page_scroll_delta(int pageDelta, int nativeDelta)
    {
        Assert.Equal(nativeDelta, MacInputController.ToNativeWheelDelta(pageDelta));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(-500)]
    public void Scroll_delta_is_distributed_over_many_small_steps(int delta)
    {
        var steps = MacInputController.SplitScrollDelta(delta);

        Assert.Equal(24, steps.Count);
        Assert.Equal(delta, steps.Sum());
        Assert.All(steps, step => Assert.True(Math.Abs(step) <= 21));
    }

    [Fact]
    public void Zero_scroll_has_no_steps()
    {
        Assert.Empty(MacInputController.SplitScrollDelta(0));
    }

    [Fact]
    public void Native_wheel_delta_rejects_the_unnegatable_integer()
    {
        Assert.Throws<OverflowException>(() => MacInputController.ToNativeWheelDelta(int.MinValue));
    }
}
