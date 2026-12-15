using System.Windows;

namespace AiKeypad.Tests;

public class PositionAndStateTests
{
    private static readonly MonitorArea Primary = new(new(0, 0, 1920, 1040), 1, true);
    private static readonly MonitorArea Left = new(new(-2560, -200, 2560, 1400), 1.5, false);

    [Fact]
    public void NegativeCoordinatesOnScaledSecondaryArePreserved()
    {
        var result = PositionStore.Restore(-2000, -100, [Primary, Left]);
        Assert.Equal(new(-2000, -100, 510, 300), result);
    }
    [Theory]
    [InlineData(1920, 1000)] [InlineData(-9000, 0)] [InlineData(0, -1)] [InlineData(int.MaxValue, int.MaxValue)]
    public void OffscreenPositionReturnsToPrimaryBottomRight(int x, int y)
    {
        var result = PositionStore.Restore(x, y, [Primary, Left]);
        Assert.Equal(new(1564, 824, 340, 200), result);
        Assert.True(Primary.Work.Contains(result));
    }
    [Fact]
    public void InitialPositionUsesScaledPrimaryWorkAreaAndMargin()
    {
        var scaled = new MonitorArea(new(1920, 0, 2560, 1400), 2, true);
        Assert.Equal(new(3768, 968, 680, 400), PositionStore.Restore(null, null, [Left, scaled]));
    }
    [Fact]
    public void RemovingSecondaryRecoversItsSavedPosition()
    {
        var result = PositionStore.Restore(-2000, -100, [Primary]);
        Assert.Equal(new(1564, 824, 340, 200), result);
    }
    [Fact]
    public void ForegroundPanelRetainsTargetButOtherApplicationsClearIt()
    {
        var old = new Target(123, TargetApp.Codex);
        var other = new Target(456, TargetApp.None);
        Assert.Equal(old, TargetTracker.RetainForPanel(old, other, true));
        Assert.Equal(other, TargetTracker.RetainForPanel(old, other, false));
    }

}
