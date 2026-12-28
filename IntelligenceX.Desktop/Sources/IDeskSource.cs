using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>
/// Something the app can learn from: the agents on this PC, a Ledger, provider limits. Adding a provider or a machine
/// means adding a source; no view knows which sources exist.
/// </summary>
internal interface IDeskSource : IAsyncDisposable {
    /// <summary>Runs until cancelled and calls <paramref name="report"/> with a complete part whenever something changed.</summary>
    Task RunAsync(Action<DeskPart> report, CancellationToken token);

    /// <summary>Delivers an answer the person picked, or does what the request's action says when it has no link. Only the
    /// source that made the request is asked; false means nothing happened.</summary>
    Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) => Task.FromResult(false);
}

/// <summary>A source that is read on a timer.</summary>
internal abstract class PolledSource(TimeSpan every, TimeProvider? time = null) : IDeskSource {
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Readings _readings = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private DeskPart _last = DeskPart.Empty;

    protected abstract Task<DeskPart> ReadAsync(CancellationToken token);

    public virtual Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) => Task.FromResult(false);

    /// <summary>What to tell the person when a read fails.</summary>
    protected abstract string Explain(Exception error);

    /// <summary>What still holds after a read that failed.</summary>
    protected virtual DeskPart Fail(DeskPart last) => last;

    /// <summary>Reads now instead of at the next turn.</summary>
    protected void ReadNow() {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        using var timer = new PeriodicTimer(every, _time);
        var tick = timer.WaitForNextTickAsync(token).AsTask();
        var woken = _wake.WaitAsync(token);
        while (true) {
            DeskPart part;
            try { part = _last = await ReadAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) {
                DeskLog.Write(GetType().Name + ": " + error.Message);
                // The rest stays as it was last known, but a limit soon says nothing any more.
                part = Fail(_last) with { Problem = Explain(error), Limits = _last.Limits.Select(Readings.Missing).ToArray() };
            }
            report(part with { Limits = _readings.Take(part.Limits, _time.GetUtcNow()) });
            await await Task.WhenAny(tick, woken).ConfigureAwait(false);
            if (woken.IsCompleted) woken = _wake.WaitAsync(token);
            if (tick.IsCompleted) tick = timer.WaitForNextTickAsync(token).AsTask();
        }
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
