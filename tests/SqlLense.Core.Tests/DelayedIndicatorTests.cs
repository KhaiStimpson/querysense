using System.Diagnostics;
using SqlLense.Ui;
using Xunit;

namespace SqlLense.Core.Tests;

public class DelayedIndicatorTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(GaugeMotion.LoadingDelay);
    private static readonly TimeSpan Minimum = TimeSpan.FromMilliseconds(GaugeMotion.LoadingMin);

    [Fact]
    public async Task Fast_work_never_shows_the_indicator()
    {
        int shown = 0;
        DelayedIndicator indicator = DelayedIndicator.Start(() => { Interlocked.Increment(ref shown); return Task.CompletedTask; });
        await Task.Delay(50);
        Stopwatch clock = Stopwatch.StartNew();
        await indicator.CompleteAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(100), $"Completing took {clock.ElapsedMilliseconds} ms");

        await Task.Delay(Delay + TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, shown);
        Assert.False(indicator.WasShown);
    }

    [Fact]
    public async Task Slow_work_shows_the_indicator_after_the_delay_and_keeps_it_for_the_minimum()
    {
        Stopwatch clock = Stopwatch.StartNew();
        TaskCompletionSource<TimeSpan> shown = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        DelayedIndicator indicator = DelayedIndicator.Start(() => { shown.SetResult(clock.Elapsed); return Task.CompletedTask; });

        // The work ends just after the label appears.
        TimeSpan shownAt = await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await indicator.CompleteAsync();

        Assert.True(indicator.WasShown);
        Assert.True(shownAt >= Delay - TimeSpan.FromMilliseconds(15), $"Shown at {shownAt}");
        Assert.True(clock.Elapsed - shownAt >= Minimum - TimeSpan.FromMilliseconds(15), $"Shown for only {clock.Elapsed - shownAt}");
    }

    [Fact]
    public async Task Work_longer_than_the_minimum_is_not_held_up()
    {
        DelayedIndicator indicator = DelayedIndicator.Start(() => Task.CompletedTask);
        await Task.Delay(Delay + Minimum + TimeSpan.FromMilliseconds(100));
        Stopwatch clock = Stopwatch.StartNew();
        await indicator.CompleteAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(100), $"Completing took {clock.ElapsedMilliseconds} ms");
    }
}
