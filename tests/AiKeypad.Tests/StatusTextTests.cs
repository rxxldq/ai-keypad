namespace AiKeypad.Tests;

public class StatusTextTests
{
    private static readonly Target Claude = new(123, TargetApp.Claude);
    [Fact]
    public void NoTargetShowsHintAndAcquiringTargetShowsReady()
    {
        Assert.Equal("请切到目标应用", StatusText.ForTarget(StatusText.Initial, default).Text);
        Assert.Equal("就绪", StatusText.ForTarget(StatusText.Initial, Claude).Text);
    }
    [Theory]
    [InlineData("已点击：始终允许")]
    [InlineData("已丢弃 1 个违规或跨类重复名称")]
    [InlineData("已发出点击，应用未回应，请先查看结果")]
    public void SameTargetEventsPreserveResultOrNotice(string message)
    {
        var state = StatusText.WithMessage(StatusText.ForTarget(StatusText.Initial, Claude), message);
        Assert.Equal(state, StatusText.ForTarget(state, Claude));
    }
    [Fact]
    public void DifferentTargetMayClearResultAndNoTargetRestoresHint()
    {
        var state = StatusText.WithMessage(StatusText.ForTarget(StatusText.Initial, Claude), "已点击：批准一次");
        var changed = StatusText.ForTarget(state, new(456, TargetApp.Codex));
        Assert.Equal("就绪", changed.Text); Assert.False(changed.HasMessage);
        Assert.Equal("请切到目标应用", StatusText.ForTarget(changed, default).Text);
    }
    [Fact]
    public void UnsupportedWindowEventsPreservePendingNotice()
    {
        var state = StatusText.WithMessage(StatusText.Initial, "名称文件损坏，使用默认名称");
        Assert.Equal(state, StatusText.ForTarget(state, new(777, TargetApp.None)));
    }

    [Fact]
    public void MessageSurvivesUnsupportedWindowAndReturnToOriginalTarget()
    {
        var original = StatusText.WithMessage(StatusText.ForTarget(StatusText.Initial, Claude), "已点击：始终允许");
        var away = StatusText.ForTarget(original, new(777, TargetApp.None));
        Assert.Equal(original, away);
        Assert.Equal(original, StatusText.ForTarget(away, Claude));
    }

    [Fact]
    public void MessageSurvivesUnsupportedWindowUntilAnotherValidTargetArrives()
    {
        var original = StatusText.WithMessage(StatusText.ForTarget(StatusText.Initial, Claude), "已点击：批准一次");
        var away = StatusText.ForTarget(original, new(777, TargetApp.None));
        Assert.Equal(original, away);
        var nextTarget = new Target(456, TargetApp.Codex);
        var changed = StatusText.ForTarget(away, nextTarget);
        Assert.Equal(nextTarget, changed.Target);
        Assert.Equal("就绪", changed.Text);
        Assert.False(changed.HasMessage);
    }
}
