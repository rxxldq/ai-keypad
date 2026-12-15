using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class TransitionTests
{
    private sealed record Sample(double Milliseconds, double BodyOpacity, double Width, int Images, int Titles, double HeadingOpacity);

    // Runs SetDetail on a real (off-screen) window and samples the visual state while the animation plays.
    private static (List<Sample> Samples, double Start, double End) Switch(bool animated)
    {
        List<Sample> samples = []; double start = 0, end = 0; Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                WorkMonitorWindow? window = null;
                try
                {
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
                    Theme.Apply("green"); Motion.Override = animated;
                    using var f = new ServiceFiles(); var missing = f.FilePath("missing");
                    await using var service = new WorkMonitorService(new(missing, missing, missing, missing, missing, missing), TimeSpan.FromHours(1));
                    window = new WorkMonitorWindow(service) { Left = -20000, Top = -20000, ShowActivated = false };
                    window.Show(); await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    await Task.Delay(300); var watch = Stopwatch.StartNew(); start = window.Width;
                    var host = (Grid)window.Content;
                    var body = PresentationTests.Tree(host).OfType<ScrollViewer>().First();
                    Sample Take() => new(watch.Elapsed.TotalMilliseconds, window.BodyOpacity, window.Width,
                        PresentationTests.Tree(host).OfType<Image>().Count(), PresentationTests.Tree(host).OfType<TextBlock>().Count(t => t.Text == "任务与分工"), window.HeadingOpacity);
                    // A dispatcher timer can miss the final opacity change immediately before the synchronous resize.
                    var opacity = DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, typeof(ScrollViewer));
                    EventHandler beforeResize = (_, _) =>
                    {
                        if (window.Width == start && window.BodyOpacity <= .1) samples.Add(Take());
                    };
                    opacity.AddValueChanged(body, beforeResize);
                    try
                    {
                        window.SetDetail(true, false);
                        samples.Add(Take());
                        while (watch.Elapsed < TimeSpan.FromMilliseconds(600)) { await Task.Delay(3); samples.Add(Take()); }
                    }
                    finally { opacity.RemoveValueChanged(body, beforeResize); }
                    end = window.Width; window.Close(); window = null;}
                catch (Exception e) { failure = e; }
                finally { Motion.Override = null; window?.Close(); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return (samples, start, end);
    }

    [Fact]
    public void SwitchingFadesTheOldBodyOutInPlaceThenResizesThenFadesTheNewBodyInWithoutAGhost()
    {
        var (samples, start, end) = Switch(animated: true);
        Assert.NotEqual(start, end);
        // Never two copies of anything: no overlay picture, one title bar, and the title bar never fades.
        Assert.All(samples, s => { Assert.Equal(0, s.Images); Assert.Equal(1, s.Titles); Assert.Equal(1, s.HeadingOpacity); });
        var resized = samples.First(s => s.Width != start);
        // The window keeps its old size while the old body is fading out, and only changes once that body is invisible.
        Assert.True(resized.Milliseconds <= Motion.SwapOutMs + 400);
        var previous = samples.TakeWhile(s => s.Width == start).ToArray();
        // WPF's composition clock can include part of a frame before the first wall-clock sample.
        // The opacity sequence is the observable contract, regardless of that frame's phase.
        Assert.Contains(previous, s => s.BodyOpacity is > .1 and < .95);
        Assert.True(previous.Min(s => s.BodyOpacity) <= .1, "the old body was not faded out before the resize");
        Assert.True(resized.BodyOpacity <= .15, "opacity at the resize was " + resized.BodyOpacity);
        Assert.Equal(1, samples[^1].BodyOpacity, 3);
        Assert.Contains(samples.SkipWhile(s => s.Width == start), s => s.BodyOpacity is > .1 and < .95);
    }

    [Fact]
    public void WithAnimationsOffTheSwitchIsImmediate()
    {
        var (samples, start, end) = Switch(animated: false);
        Assert.NotEqual(start, end); Assert.Equal(end, samples[0].Width); Assert.All(samples, s => { Assert.Equal(1, s.BodyOpacity); Assert.Equal(0, s.Images); });
    }
}
