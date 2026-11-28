namespace Jalium.Works.Sdk;

// A result can only publish while its request is still the current one. Cancellation alone
// is insufficient when a native operation finishes normally after receiving Cancel.
internal sealed class LatestUiRequest : IDisposable
{
    private readonly object _gate = new();
    private Request? _current;
    private bool _closed;

    internal Request? Begin()
    {
        Request? previous;
        Request next;
        lock (_gate)
        {
            if (_closed) return null;
            previous = _current;
            _current = next = new Request(this);
        }
        previous?.Cancel();
        return next;
    }

    internal void Cancel() => Reset(close: false);
    public void Dispose() => Reset(close: true);

    private void Reset(bool close)
    {
        Request? previous;
        lock (_gate)
        {
            _closed |= close;
            previous = _current;
            _current = null;
        }
        previous?.Cancel();
    }

    private bool IsCurrent(Request request)
    {
        lock (_gate) return ReferenceEquals(_current, request);
    }

    private void Complete(Request request)
    {
        lock (_gate)
            if (ReferenceEquals(_current, request)) _current = null;
    }

    internal sealed class Request : IDisposable
    {
        private readonly LatestUiRequest _owner;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _source = new();
        private Task? _cancel;
        private bool _disposed;

        internal Request(LatestUiRequest owner)
        {
            _owner = owner;
            Token = _source.Token;
        }

        internal CancellationToken Token { get; }
        internal bool IsCurrent => _owner.IsCurrent(this);

        internal void Cancel()
        {
            lock (_gate)
                if (!_disposed) _cancel ??= _source.CancelAsync();
        }

        public void Dispose()
        {
            _owner.Complete(this);
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_cancel is { } pending) _ = DisposeAfterCancellationAsync(pending);
                else _source.Dispose();
            }
        }

        private async Task DisposeAfterCancellationAsync(Task cancellation)
        {
            await cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _source.Dispose();
        }
    }
}

// The PDF renderer may retain its input until the last native page operation has settled.
internal sealed class PdfResourceLifetime(IDisposable resource) : IDisposable
{
    private readonly object _gate = new();
    private int _active;
    private bool _closed;

    internal IDisposable Retain()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _active++;
            return new Lease(this);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            if (_active != 0) return;
        }
        resource.Dispose();
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_active != 0 || !_closed) return;
        }
        resource.Dispose();
    }

    private sealed class Lease(PdfResourceLifetime owner) : IDisposable
    {
        private PdfResourceLifetime? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
