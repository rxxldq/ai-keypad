using System.IO;
using System.Text.Json.Nodes;

namespace AiKeypad.Tests;

// Release 1, part A: the panel remembers where the user put it; expanding only borrows space.
public sealed class Release1AnchorTests
{
    private static readonly PixelRect Work = new(0, 0, 1920, 1040);
    private const int Collapsed = 200, Expanded = 520, Width = 340;

    // A window as the program drives it: a position the user chose, a Fit that places it, and the bounds Windows reports back.
    private sealed class SimulatedPanel
    {
        internal readonly PanelAnchor Anchor = new();
        internal PixelRect Bounds;
        internal SimulatedPanel(int left, int top, int height = Collapsed) { Anchor.Place(left, top); Bounds = new(left, top, Width, height); Fit(height); }
        internal void Fit(int height, bool settle = false, PixelRect? work = null)
        {
            if (settle) Anchor.Observe(Bounds);
            var (left, top) = Anchor.Resolve(Width, height, work ?? Work, settle);
            Bounds = new(left, top, Width, height); Anchor.Applied(Bounds);
        }
        // The user drags the window: Windows moves it, then reports the new bounds.
        internal void Drag(int left, int top) { Bounds = Bounds with { Left = left, Top = top }; Anchor.Observe(Bounds); }
        internal void Minimize() { Anchor.Observe(new(-32000, -32000, 160, 28)); }
    }

    [Theory]
    [InlineData(824)] [InlineData(0)] [InlineData(400)] [InlineData(840)]
    public void ExpandingAndCollapsingReturnsToTheSpotTheUserChose(int top)
    {
        var panel = new SimulatedPanel(1564, top);
        Assert.Equal(top, panel.Bounds.Top);
        panel.Fit(Expanded);
        Assert.Equal(Math.Min(top, Work.Bottom - Expanded), panel.Bounds.Top);
        panel.Fit(Expanded + 80); panel.Fit(Expanded);
        panel.Fit(Collapsed);
        Assert.Equal(top, panel.Bounds.Top); Assert.Equal(1564, panel.Bounds.Left);
    }
    [Fact]
    public void AnExpandedPanelThatMovedUpIsSavedAtTheUsersSpot()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        Assert.True(panel.Bounds.Top < 824);
        var saved = panel.Anchor.ForSave(panel.Bounds);
        Assert.Equal(824, saved.Top); Assert.Equal(1564, saved.Left);
        using var files = new ServiceFiles(); var path = files.FilePath("position.json");
        Assert.True(PositionStore.Save(saved, new(1564, 800, Width, Collapsed), path));
        var json = JsonNode.Parse(File.ReadAllText(path))!; Assert.Equal(824, (int)json["Y"]!); Assert.Equal(1564, (int)json["X"]!);
    }
    [Fact]
    public void NoDragMeansNothingIsWrittenEvenAfterExpanding()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        using var files = new ServiceFiles(); var path = files.FilePath("position.json");
        File.WriteAllText(path, "{\"X\":1564,\"Y\":824}"); var before = File.GetLastWriteTimeUtc(path);
        Assert.True(PositionStore.Save(panel.Anchor.ForSave(panel.Bounds), new(1564, 824, Width, Collapsed), path));
        Assert.Equal("{\"X\":1564,\"Y\":824}", File.ReadAllText(path)); Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }
    [Fact]
    public void DraggingWhileExpandedMakesThatPlaceTheNewSpot()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        panel.Drag(900, 300); panel.Fit(Expanded, settle: true);
        Assert.Equal(300, panel.Bounds.Top);
        panel.Fit(Collapsed);
        Assert.Equal(300, panel.Bounds.Top); Assert.Equal(900, panel.Bounds.Left);
        Assert.Equal(300, panel.Anchor.ForSave(panel.Bounds).Top);
    }
    [Fact]
    public void DraggingOffTheScreenTakesTheClampedPlace()
    {
        var panel = new SimulatedPanel(1000, 400);
        panel.Drag(1800, 1000); panel.Fit(Collapsed, settle: true);
        Assert.Equal(Work.Bottom - Collapsed, panel.Bounds.Top); Assert.Equal(Work.Right - Width, panel.Bounds.Left);
        panel.Fit(Expanded); panel.Fit(Collapsed);
        Assert.Equal(Work.Bottom - Collapsed, panel.Bounds.Top);
        panel.Drag(-500, -40); panel.Fit(Collapsed, settle: true);
        Assert.Equal((0, 0), (panel.Bounds.Left, panel.Bounds.Top)); Assert.Equal(0, panel.Anchor.Top);
    }
    [Fact]
    public void AMoveByAnotherProgramIsAdoptedButOwnPlacementIsNot()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        Assert.False(panel.Anchor.Observe(panel.Bounds));
        panel.Drag(200, 100); Assert.Equal((200, 100), (panel.Anchor.Left, panel.Anchor.Top));
        panel.Fit(Collapsed); Assert.Equal(100, panel.Bounds.Top);
    }
    [Fact]
    public void MinimizingAndRestoringKeepsThePlace()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        panel.Minimize(); Assert.Equal(824, panel.Anchor.Top);
        panel.Fit(Expanded); panel.Fit(Collapsed);
        Assert.Equal(824, panel.Bounds.Top); Assert.Equal(824, panel.Anchor.ForSave(panel.Bounds).Top);
    }
    [Fact]
    public void ChangingTheWorkAreaRecalculatesFromTheAnchorNotFromTheLastResult()
    {
        var panel = new SimulatedPanel(1564, 824); panel.Fit(Expanded);
        panel.Fit(Collapsed, work: new(0, 0, 1920, 700)); Assert.Equal(500, panel.Bounds.Top);
        panel.Fit(Collapsed, work: Work); Assert.Equal(824, panel.Bounds.Top);
    }
    [Fact]
    public void AnAnchorOutsideEveryScreenUsesTheExistingRecoveryRule()
    {
        var primary = new MonitorArea(Work, 1, true); var second = new MonitorArea(new(1920, 0, 1920, 1040), 1, false);
        var panel = new SimulatedPanel(2500, 300);
        Assert.False(panel.Anchor.Recover([primary, second])); Assert.Equal((2500, 300), (panel.Anchor.Left, panel.Anchor.Top));
        Assert.True(panel.Anchor.Recover([primary]));
        var expected = PositionStore.Restore(2500, 300, [primary]); Assert.Equal((expected.Left, expected.Top), (panel.Anchor.Left, panel.Anchor.Top));
    }
}
