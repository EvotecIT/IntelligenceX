namespace IntelligenceX.Ledger.Hosting;

/// <summary>Optional accounting must not take an already retrieved response away from its caller.</summary>
internal static class ReadAccounting {
    private static readonly SemaphoreSlim Slots = new(8, 8);
    private static int _missed;
    internal static int Missed => Volatile.Read(ref _missed);

    internal static async Task TryRecordAsync(Func<CancellationToken, Task> record, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (!Slots.Wait(0)) {
            Interlocked.Increment(ref _missed);
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        var ct = budget.Token;
        // SQLite can synchronously block on a busy writer beyond the cancellation deadline.
        // Bound both the response wait and outstanding operations, observing even late failures.
        var write = Task.Run(async () => {
            try {
                ct.ThrowIfCancellationRequested();
                await record(ct);
            } catch (Exception error) when (error is not OutOfMemoryException) {
                if (!token.IsCancellationRequested) Interlocked.Increment(ref _missed);
            } finally { Slots.Release(); }
        }, CancellationToken.None);
        try { await write.WaitAsync(ct); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
    }
}
