using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>
/// Something the app can learn from: the agents on this PC, a Ledger, provider limits. Adding a provider or a machine
/// means adding a source; no view knows which sources exist.
/// </summary>
internal interface IDeskSource : IAsyncDisposable {
    /// <summary>Runs until cancelled and calls <paramref name="report"/> with a complete part whenever something changed.</summary>
    Task RunAsync(Action<DeskPart> report, CancellationToken token);

    /// <summary>Delivers an answer the person picked. Only sources that offer answers are asked; false means it wasn't delivered.</summary>
    Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) => Task.FromResult(false);
}

/// <summary>A source that is read on a timer.</summary>
internal abstract class PolledSource(TimeSpan every, TimeProvider? time = null) : IDeskSource {
    private DeskPart _last = DeskPart.Empty;

    protected abstract Task<DeskPart> ReadAsync(CancellationToken token);

    /// <summary>What to tell the person when a read fails.</summary>
    protected abstract string Explain(Exception error);

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        using var timer = new PeriodicTimer(every, time ?? TimeProvider.System);
        do {
            try { _last = await ReadAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) {
                DeskLog.Write(GetType().Name + ": " + error.Message);
                _last = _last with { Problem = Explain(error) };
            }
            report(_last);
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
