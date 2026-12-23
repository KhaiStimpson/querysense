using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace SqlLense.Ui
{
    /// <summary>
    /// Shows a loading indicator the Gauge way: only if the work is still running after a delay, and then
    /// for at least a minimum time. Call <see cref="Start"/> when the work begins and await
    /// <see cref="CompleteAsync"/> when it ends, before replacing the indicator with the result.
    /// </summary>
    public sealed class DelayedIndicator
    {
        private const int Pending = 0;
        private const int Shown = 1;
        private const int Done = 2;

        private readonly Func<Task> _show;
        private readonly TimeSpan _delay;
        private readonly TimeSpan _minimum;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly Stopwatch _sinceShown = new Stopwatch();
        private int _state;
        private Task _showing = Task.CompletedTask;

        private DelayedIndicator(Func<Task> show, TimeSpan delay, TimeSpan minimum)
        {
            _show = show;
            _delay = delay;
            _minimum = minimum;
        }

        /// <summary>Whether the indicator was shown.</summary>
        public bool WasShown => Volatile.Read(ref _state) == Shown || _sinceShown.IsRunning;

        /// <summary>Starts timing with Gauge's loading-delay and loading-min.</summary>
        public static DelayedIndicator Start(Func<Task> show) =>
            Start(show, TimeSpan.FromMilliseconds(GaugeMotion.LoadingDelay), TimeSpan.FromMilliseconds(GaugeMotion.LoadingMin));

        public static DelayedIndicator Start(Func<Task> show, TimeSpan delay, TimeSpan minimum)
        {
            DelayedIndicator indicator = new DelayedIndicator(show, delay, minimum);
            indicator._showing = indicator.ShowAfterDelayAsync();
            return indicator;
        }

        /// <summary>
        /// The work is done. Returns at once if the indicator never appeared; otherwise when it has been up
        /// for the minimum time.
        /// </summary>
        public async Task CompleteAsync()
        {
            if (Interlocked.CompareExchange(ref _state, Done, Pending) == Pending)
            {
                _cancel.Cancel();
                return;
            }

            await _showing.ConfigureAwait(false);
            TimeSpan remaining = _minimum - _sinceShown.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining).ConfigureAwait(false);
            }
        }

        private async Task ShowAfterDelayAsync()
        {
            try
            {
                await Task.Delay(_delay, _cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, Shown, Pending) != Pending)
            {
                return;
            }

            _sinceShown.Start();
            await _show().ConfigureAwait(false);
        }
    }
}
