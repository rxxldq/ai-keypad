using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class UpdateCheckTests
{
    private static readonly Version Old = new(1, 2, 0), New = new(1, 10, 0);

    [Theory]
    [InlineData("""{"tag_name":"v1.10.0","draft":false,"prerelease":false}""", "1.10.0")]
    [InlineData("""{"tag_name":"v1.10.0","draft":true,"prerelease":false}""", null)]
    [InlineData("""{"tag_name":"v1.10.0","draft":false,"prerelease":true}""", null)]
    [InlineData("""{"tag_name":"v1.10.0-beta","draft":false,"prerelease":false}""", null)]
    [InlineData("""{"tag_name":"v1.10.0\n","draft":false,"prerelease":false}""", null)]
    [InlineData("""{"tag_name":"v9999999999.0.0","draft":false,"prerelease":false}""", null)]
    [InlineData("""{"message":"Not Found"}""", null)]
    [InlineData("""{"tag_name":"v1.10.0","draft":false,"prerelease":"true"}""", null)]
    [InlineData("""{"tag_name":"v1.10.0"}""", null)]
    [InlineData("[]", null)]
    public void OnlyAPlainFinishedVersionCounts(string json, string? expected) => Assert.Equal(expected, UpdateCheck.Parse(json)?.ToString());

    [Fact]
    public void TheRequestCarriesNothingAboutTheUser()
    {
        using var request = UpdateCheck.Request();
        Assert.Equal("https://api.github.com/repos/rxxldq/ai-keypad/releases/latest", request.RequestUri!.ToString());
        Assert.Equal(["Accept: application/vnd.github+json", "User-Agent: AiKeypad"], request.Headers.Select(h => h.Key + ": " + string.Join(",", h.Value)).Order());
        Assert.Null(request.Content); Assert.True(OpenLinks.IsAllowed(PublicLinks.Download));
    }

    [Fact]
    public async Task AnAskedCheckAlwaysAnswersAndAFoundVersionIsKept()
    {
        Func<Version?> answer = () => New; var seen = new List<UpdateStage>();
        using var check = new UpdateCheck(Old, _ => Task.FromResult(answer())); check.Changed += () => seen.Add(check.State.Stage);
        await check.CheckAsync(); Assert.Equal(new(UpdateStage.Available, New), check.State);
        answer = () => throw new IOException(); await check.CheckAsync(); Assert.Equal(new(UpdateStage.Available, New), check.State);
        answer = () => Old; await check.CheckAsync(); Assert.Equal(new(UpdateStage.Latest), check.State);
        answer = () => null; await check.CheckAsync(); Assert.Equal(new(UpdateStage.Failed), check.State);
        Assert.Equal([UpdateStage.Checking, UpdateStage.Available, UpdateStage.Checking, UpdateStage.Available, UpdateStage.Checking, UpdateStage.Latest, UpdateStage.Checking, UpdateStage.Failed], seen);
    }

    [Fact]
    public async Task ADailyCheckIsSilentWhenItFailsAndSharesItsRequestWithAClick()
    {
        var count = 0; var gate = new TaskCompletionSource<Version?>();
        using var check = new UpdateCheck(Old, _ => { count++; return gate.Task; });
        var daily = check.CheckAsync(false); Assert.Equal(UpdateStage.None, check.State.Stage);
        gate.SetException(new IOException()); await daily; Assert.Equal(UpdateStage.None, check.State.Stage);
        gate = new(); daily = check.CheckAsync(false); var click = check.CheckAsync(); Assert.Equal(UpdateStage.Checking, check.State.Stage);
        gate.SetResult(null); await daily; await click; Assert.Equal(UpdateStage.Failed, check.State.Stage); Assert.Equal(2, count);
    }

    [Fact]
    public async Task NothingIsAskedUnlessTurnedOnAndItStopsWhenTurnedOff()
    {
        var count = 0;
        using var check = new UpdateCheck(Old, _ => { Interlocked.Increment(ref count); return Task.FromResult<Version?>(Old); }, TimeSpan.FromMilliseconds(20));
        check.SetAutomatic(false); await Task.Delay(80); Assert.Equal(0, count);
        check.SetAutomatic(true); check.SetAutomatic(true);
        for (var i = 0; i < 100 && Volatile.Read(ref count) < 3; i++) await Task.Delay(20);
        Assert.True(Volatile.Read(ref count) >= 3);
        check.SetAutomatic(false); await Task.Delay(60); var stopped = Volatile.Read(ref count); await Task.Delay(120); Assert.Equal(stopped, Volatile.Read(ref count));
    }

    [Fact]
    public async Task TurningItOffDropsADailyRequestUnderWayButNotAnAskedOne()
    {
        var tokens = new List<CancellationToken>(); var gates = new List<TaskCompletionSource<Version?>>();
        using var check = new UpdateCheck(Old, token => { tokens.Add(token); gates.Add(new()); return gates[^1].Task; });
        check.SetAutomatic(true); Assert.Single(tokens); check.SetAutomatic(false); Assert.True(tokens[0].IsCancellationRequested);
        // A click right after it gets a request of its own; the dropped answer changes nothing.
        var click = check.CheckAsync(); Assert.Equal(2, tokens.Count); gates[0].SetResult(New); Assert.Equal(new(UpdateStage.Checking), check.State);
        gates[1].SetResult(Old); await click; Assert.Equal(new(UpdateStage.Latest), check.State);
        check.SetAutomatic(true); click = check.CheckAsync(); check.SetAutomatic(false); Assert.Equal(3, tokens.Count); Assert.False(tokens[2].IsCancellationRequested);
        gates[2].SetResult(New); await click; Assert.Equal(UpdateStage.Available, check.State.Stage);
    }

    [Fact]
    public async Task ClosingTheProgramDropsAnUnfinishedCheck()
    {
        var gate = new TaskCompletionSource<Version?>(); var check = new UpdateCheck(Old, _ => gate.Task); var running = check.CheckAsync();
        check.Dispose(); var changes = 0; check.Changed += () => changes++;
        gate.SetResult(New); await running; Assert.Equal(0, changes); Assert.Null(check.State.Newer);
    }

    [Fact]
    public void TheSettingIsOffForEveryoneAndIsRemembered()
    {
        using var files = new ServiceFiles(); var path = files.FilePath("settings.json"); File.WriteAllText(path, "{}");
        var store = new SettingsStore(path); var loaded = store.Load(); Assert.False(loaded.AutoUpdateCheck); Assert.False(SettingsStore.FirstRun.AutoUpdateCheck);
        store.Save(loaded with { AutoUpdateCheck = true }); Assert.True(new SettingsStore(path).Load().AutoUpdateCheck);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsShowTheVersionAndOneAction(bool english) => PresentationTests.Sta(() =>
    {
        var old = Loc.Choice; Loc.Choose(english ? UiLanguage.English : UiLanguage.Chinese);
        try
        {
            var host = new FakeGuideHost(); var view = new GuideView(host, version: "1.2.0"); view.Show(GuidePage.Settings);
            Button Named(string key) => GuideFixture.Laid(view).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Loc.Get(key));
            void Click(string key) => Named(key).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            foreach (var (stage, text) in new[] { (UpdateStage.None, Loc.Format("update.current", "1.2.0")), (UpdateStage.Checking, Loc.Get("update.checking")), (UpdateStage.Latest, Loc.Format("update.latest", "1.2.0")), (UpdateStage.Failed, Loc.Get("update.failed")), (UpdateStage.Available, Loc.Format("update.available", New)) })
            {
                host.Update = new(stage, stage == UpdateStage.Available ? New : null); view.SettingsChanged();
                var label = GuideFixture.Laid(view).OfType<TextBlock>().Single(t => t.Text == text);
                label.Measure(new(double.PositiveInfinity, double.PositiveInfinity)); Assert.True(label.ActualWidth >= label.DesiredSize.Width - .5, text + " is cut off");
                Assert.Equal(stage != UpdateStage.Checking, Named(stage == UpdateStage.Available ? "update.get" : "update.check").IsEnabled);
            }
            PresentationTests.Save("settings-update-" + (english ? "en" : "zh"), view); view.SettingsChanged();
            Click("update.get"); Assert.Equal([PublicLinks.Download], host.Links);
            host.Update = new(UpdateStage.Latest); view.SettingsChanged(); Click("update.check"); Assert.Contains("update", host.Calls);
            Assert.False(host.Current.AutoUpdateCheck); Click("update.auto"); Assert.True(host.Current.AutoUpdateCheck);
        }
        finally { Loc.Choose(old); }
    });

    [Fact]
    public void ANewVersionPutsADotOnTheGearAndNothingElse() => PresentationTests.Sta(() =>
    {
        var panel = Fixture.Panel(); panel.Render(); var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth); PresentationTests.Layout(root);
        Button Gear() => PresentationTests.Tree(root).OfType<Button>().Single(b => AutomationProperties.GetName(b).StartsWith(Loc.Get("settings.title")));
        int Dots() => PresentationTests.Tree(Gear()).OfType<System.Windows.Shapes.Ellipse>().Count();
        var height = root.ActualHeight; Assert.Equal(0, Dots());
        panel.NewVersion = "1.10.0"; panel.Render(); PresentationTests.Layout(root);
        Assert.Equal(1, Dots()); Assert.Equal(Loc.Format("update.gear", "1.10.0"), Gear().ToolTip); Assert.Equal(height, root.ActualHeight);
        PresentationTests.SaveRendered("panel-update", root, "");
        panel.NewVersion = null; panel.Render(); PresentationTests.Layout(root); Assert.Equal(0, Dots()); Assert.Equal(Loc.Get("settings.title"), Gear().ToolTip);
    });
}
