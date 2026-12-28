using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AiKeypad;

namespace AiKeypad.Tests;

// The old 340x200/eight-always-visible-keys assertions were superseded by task card 5.
[Collection("Presentation")]
public sealed class FixWindowTests
{
    private static void Inspect(Action<PanelView, FrameworkElement> inspect) => PresentationTests.Sta(() =>
    {
        Motion.Override = false; var panel = Fixture.Panel(); panel.Render();
        var surface = new SoftSurface(panel, "Shell", 32, new Thickness(11)) { Width = PanelView.ShellWidth }; surface.Resources.MergedDictionaries.Add(Theme.Resources);
        surface.Measure(new Size(PanelView.ShellWidth, double.PositiveInfinity)); surface.Arrange(new Rect(0, 0, PanelView.ShellWidth, surface.DesiredSize.Height)); surface.UpdateLayout();
        inspect(panel, surface); Motion.Override = null;
    });
    [Theory]
    [InlineData(12, 100)] [InlineData(350, 100)] [InlineData(170, 5)]
    public void BlankPointsHitTheEventSurfaceOrItsDescendants(double x, double y) => Inspect((_, surface) =>
    {
        var hit = VisualTreeHelper.HitTest(surface, new Point(x, y)); Assert.NotNull(hit);
        DependencyObject? ancestor = hit.VisualHit; while (ancestor is not null && ancestor != surface) ancestor = VisualTreeHelper.GetParent(ancestor); Assert.Same(surface, ancestor);
    });
    [Fact]
    public void NewChatReceivesHitInsteadOfBlankDragSurface() => Inspect((panel, surface) =>
    {
        var chat = Answer3Tests.NewChatButton(panel);
        var point = chat.TranslatePoint(new Point(chat.ActualWidth / 2, chat.ActualHeight / 2), surface);
        var hit = VisualTreeHelper.HitTest(surface, point); Assert.NotNull(hit); DependencyObject? ancestor = hit.VisualHit;
        while (ancestor is not null && ancestor is not Button) ancestor = VisualTreeHelper.GetParent(ancestor); Assert.Same(chat, ancestor);
    });
    [Fact]
    public void TemporaryNoticeAndTargetChangeKeepTheNewChatControl() => Inspect((panel, _) =>
    {
        var chat = Answer3Tests.NewChatButton(panel);
        panel.Notice = "已点击：始终允许"; panel.Render();
        Assert.Same(chat, Answer3Tests.NewChatButton(panel));
        panel.Notice = ""; panel.Target = default; panel.Render();
        Assert.Same(chat, Answer3Tests.NewChatButton(panel));
        Assert.True(chat.IsEnabled);
    });
}
