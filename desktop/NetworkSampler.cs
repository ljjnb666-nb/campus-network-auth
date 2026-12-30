using System;
using System.Threading;
using System.Threading.Tasks;

// UI callers on one network share a deadline. After timeout the OS call
// keeps its slot until it exits, but its result is never published.
internal sealed class NetworkSampler<T>
{
    private readonly System.Diagnostics.Stopwatch elapsed = new System.Diagnostics.Stopwatch();
    internal long WaitingSeconds { get { return Busy ? elapsed.ElapsedMilliseconds / 1000 : 0; } }
    private Task<T> worker, observation;
    private int epoch;
    internal bool Busy { get { return worker != null && !worker.IsCompleted; } }
    internal bool TimedOut { get; private set; }
    internal int Timeouts { get; private set; }

    internal Task<T> ReadAsync(Func<T> read, int generation, int timeoutMs = 5000)
    {
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException("timeoutMs");
        if (observation != null && !observation.IsCompleted)
            return epoch == generation ? observation : Task.FromResult(default(T));
        if (Busy) return Task.FromResult(default(T));
        epoch = generation;
        TimedOut = false;
        elapsed.Restart();
        worker = Task.Run<T>(() => {
            try { return read(); }
            catch (Exception) { return default(T); }
        });
        return observation = ObserveAsync(worker,timeoutMs);
    }

    private async Task<T> ObserveAsync(Task<T> current, int timeoutMs)
    {
        using (var deadline = new CancellationTokenSource())
        {
            if (await Task.WhenAny(current,Task.Delay(timeoutMs,deadline.Token)) != current)
            {
                TimedOut = true;
                Timeouts++;
                return default(T);
            }
            deadline.Cancel();
            return await current;
        }
    }
}
