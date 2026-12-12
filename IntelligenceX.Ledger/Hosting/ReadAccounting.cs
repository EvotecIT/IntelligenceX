namespace IntelligenceX.Ledger.Hosting;

/// <summary>Optional accounting must not take an already retrieved response away from its caller.</summary>
internal static class ReadAccounting {
    private static int _missed;
    internal static int Missed => Volatile.Read(ref _missed);

    internal static async Task TryRecordAsync(Func<CancellationToken, Task> record, CancellationToken token) {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        try {
            await record(budget.Token);
        } catch (Exception error) when (error is not OutOfMemoryException) {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _missed);
        }
    }
}
