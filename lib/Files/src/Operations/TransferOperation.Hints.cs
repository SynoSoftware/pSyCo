using Syno.Index;

namespace Syno.Files;

internal sealed partial class TransferOperation
{
    private sealed class FileHints(IndexClient index, CancellationToken token) : IDisposable
    {
        private const ulong LargeFileBytes = 32UL * 1024 * 1024;
        private const int NativeNameLimit = 256;
        private CancellationTokenSource? _stop;
        private Task<IndexOutcome<IReadOnlyList<IndexedEntry>>>? _pending;
        private HashSet<string>? _seen;
        private Queue<IndexedEntry>? _ready;
        private HashSet<string>? _placed;

        internal FileHints? Start(string folder)
        {
            if (_stop is not null)
                return null;

            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _seen = new(StringComparer.OrdinalIgnoreCase);
            _pending = index.ReadFileHintsAsync(folder, LargeFileBytes, EstimateTimeout, _stop.Token);
            return this;
        }

        internal IndexedEntry? Next()
        {
            if (_seen is not { } seen)
                return null;
            if (_pending is { IsCompleted: true } ready)
            {
                _pending = null;
                if (ready.IsCompletedSuccessfully && ready.Result is IndexOutcome<IReadOnlyList<IndexedEntry>>.Available result)
                    _ready = new(result.Value);
                else
                    _ = ready.Exception;
            }

            while (_ready?.TryDequeue(out var hint) == true)
            {
                if (!seen.Contains(hint.Name))
                    return hint;
            }
            if (_pending is null)
                _seen = null;
            return null;
        }

        internal bool TryVisit(string name)
        {
            Remember(name);
            if (_placed?.Remove(name) != true)
                return true;

            if (_placed.Count == 0)
                _placed = null;
            return false;
        }

        internal void Placed(string name)
        {
            Remember(name);
            (_placed ??= new(StringComparer.Ordinal)).Add(name);
        }

        private void Remember(string name)
        {
            if (_seen is { } seen && seen.Add(name) && seen.Count >= NativeNameLimit)
                _seen = null;
        }

        public void Dispose()
        {
            if (_stop is { } stop)
                _ = CloseAsync(stop, _pending);
        }

        private static async Task CloseAsync(CancellationTokenSource stop, Task? pending)
        {
            using (stop)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                if (pending is not null)
                    await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
