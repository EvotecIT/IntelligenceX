using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Runs the sources and publishes one merged snapshot. A failing source never stops the others.</summary>
internal sealed class DeskHub(IReadOnlyList<IDeskSource> sources, TimeSpan freshFor, TimeProvider? time = null) : IAsyncDisposable {
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DeskPart?[] _parts = new DeskPart?[sources.Count];
    private readonly CancellationTokenSource _life = new();
    private readonly Lock _gate = new();
    private Task _running = Task.CompletedTask;

    /// <summary>Raised on a background thread, one snapshot after the other. A handler only passes it on.</summary>
    public event Action<DeskSnapshot>? Changed;

    public void Start() => _running = Task.WhenAll(sources.Select((source, index) => Task.Run(() => RunAsync(source, index))));

    /// <summary>Merges again without new data, so ages and folds follow the clock.</summary>
    public void Refresh() => Publish(null, 0);

    public async Task<bool> AnswerAsync(NeedItem need, string answer) {
        for (var index = 0; index < sources.Count; index++) {
            bool owns;
            lock (_gate) owns = _parts[index]?.Needs.Any(item => item.Key == need.Key) == true;
            if (!owns) continue;
            try { return await sources[index].AnswerAsync(need, answer, _life.Token).ConfigureAwait(false); }
            catch (Exception error) when (!_life.IsCancellationRequested) {
                // A delivery that ran out of time counts as one that failed.
                DeskLog.Write("Answer not delivered: " + error.Message);
                return false;
            }
        }
        return false;
    }

    private async Task RunAsync(IDeskSource source, int index) {
        try { await source.RunAsync(part => Publish(part, index), _life.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception error) {
            DeskLog.Write(source.GetType().Name + " stopped: " + error);
            Publish((_parts[index] ?? DeskPart.Empty) with { Problem = "Part of this view stopped updating. Restart IntelligenceX to bring it back." }, index);
        }
    }

    private void Publish(DeskPart? part, int index) {
        lock (_gate) {
            if (part is not null) _parts[index] = part;
            // Handed out before the next one can be made, so an older snapshot never arrives after a newer one.
            Changed?.Invoke(DeskMerge.Merge(_parts, _time.GetUtcNow(), freshFor));
        }
    }

    public async ValueTask DisposeAsync() {
        await _life.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
        foreach (var source in sources) await source.DisposeAsync().ConfigureAwait(false);
        _life.Dispose();
    }
}
