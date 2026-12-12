using System.Diagnostics;

namespace Flow.Core;

// Each application shares one FIFO queue per direction. A connection returns
// to the tail after one slice so that parallel transfers cannot multiply its cap.
internal sealed class ProxyBandwidth
{
    readonly object gate = new();
    readonly LinkedList<TaskCompletionSource> waiters = new();
    TaskCompletionSource changed = Signal();
    bool inUse;
    long rate;
    double credit;
    long updated = Stopwatch.GetTimestamp();

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void SetRate(long bytesPerSecond)
    {
        lock (gate)
        {
            if (rate == bytesPerSecond) return;
            Volatile.Write(ref rate, bytesPerSecond);
            credit = 0;
            updated = Stopwatch.GetTimestamp();
            var previous = changed;
            changed = Signal();
            previous.TrySetResult();
        }
    }

    // Uncapped transfers shouldn't serialize every buffer on a per-app lock.
    // The slow path checks the rate again under the lock for live changes.
    public ValueTask<int> AllowAsync(int remaining, CancellationToken token) =>
        Volatile.Read(ref rate) == 0 ? new(remaining) : WaitForSliceAsync(remaining, token);

    async ValueTask<int> WaitForSliceAsync(int remaining, CancellationToken token)
    {
        LinkedListNode<TaskCompletionSource>? turn = null;
        lock (gate)
        {
            if (rate == 0) return remaining;
            if (inUse) turn = waiters.AddLast(Signal());
            else inUse = true;
        }

        if (turn != null)
        {
            try { await turn.Value.Task.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                lock (gate)
                {
                    if (turn.List != null) waiters.Remove(turn);
                    else ReleaseTurn();
                }
                throw;
            }
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task change;
                int delay;
                lock (gate)
                {
                    if (rate == 0) return remaining;
                    long now = Stopwatch.GetTimestamp();
                    double seconds = Stopwatch.GetElapsedTime(updated, now).TotalSeconds;
                    updated = now;
                    credit = Math.Min(Math.Max(1d, rate / 8d), credit + seconds * rate);
                    int slice = (int)Math.Min(remaining, Math.Max(1, rate / 40));
                    if (credit >= slice)
                    {
                        credit -= slice;
                        return slice;
                    }
                    delay = Math.Max(1, (int)Math.Ceiling((slice - credit) * 1000 / rate));
                    change = changed.Task;
                }
                await Task.WhenAny(change, Task.Delay(delay, token)).ConfigureAwait(false);
            }
        }
        finally { lock (gate) ReleaseTurn(); }
    }

    void ReleaseTurn()
    {
        var first = waiters.First;
        if (first == null) { inUse = false; return; }
        waiters.RemoveFirst();
        first.Value.TrySetResult();
    }
}
