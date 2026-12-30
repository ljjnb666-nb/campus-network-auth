using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Called on the desktop synchronization context. Only the transport runs off-thread.
internal sealed class UpdateChecks : IDisposable
{
    internal enum Outcome { Verified, Timeout, Failed }
    internal sealed class Result
    {
        internal readonly Outcome Status;
        internal readonly UpdateOffer Offer;
        internal readonly int Revision;
        internal Result(Outcome status, UpdateOffer offer, int revision)
        {
            Status = status;
            Offer = offer;
            Revision = revision;
        }
    }

    private readonly Func<CancellationToken, Task<UpdateOffer>> query;
    private readonly UpdatePolicyLease policy = new UpdatePolicyLease();
    private CancellationTokenSource active;
    private Task<Result> pending;
    private int revision;
    private bool disposed;
    internal int ConsentRevision { get; private set; }
    internal bool Busy { get { return pending != null && !pending.IsCompleted; } }
    internal string RequiredVersion
    {
        get { return policy.RequiredVersion(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp()); }
    }

    internal UpdateChecks(Func<CancellationToken, Task<UpdateOffer>> query) { this.query = query; }

    internal bool IsCurrent(Result result)
    {
        return !disposed && result != null && result.Revision == revision;
    }

    internal void ConsentChanged()
    {
        ConsentRevision++;
        Supersede();
    }

    // The panel waits for the old query before using the single helper.
    internal Task Supersede()
    {
        revision++;
        var prior = Busy ? pending : null;
        if (active != null) active.Cancel();
        return prior;
    }

    internal void ObserveManual(UpdateOffer offer)
    {
        if (disposed) return;
        Supersede();
        Observe(offer);
    }

    private void Observe(UpdateOffer offer)
    {
        policy.Observe(offer, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp());
    }

    internal Task<Result> RefreshAsync()
    {
        if (disposed) return Task.FromResult<Result>(null);
        if (!Busy) pending = RunAsync(++revision);
        return pending;
    }

    private async Task<Result> RunAsync(int generation)
    {
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
        {
            active = timeout;
            try
            {
                var offer = await query(timeout.Token);
                if (generation != revision) return null;
                timeout.Token.ThrowIfCancellationRequested();
                Observe(offer);
                return new Result(Outcome.Verified, offer, generation);
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is System.ComponentModel.Win32Exception ||
                    error is OperationCanceledException || error is InvalidOperationException ||
                    error is ArgumentException || error is UnauthorizedAccessException ||
                    error is System.Security.SecurityException)) throw;
                if (generation != revision) return null;
                return new Result(error is OperationCanceledException ? Outcome.Timeout : Outcome.Failed,
                    null, generation);
            }
            finally { active = null; }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Supersede();
    }
}
