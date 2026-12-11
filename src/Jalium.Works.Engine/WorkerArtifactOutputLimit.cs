using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed class WorkerOutputLimitException() : IOException("工作进程的输出超出文件大小上限。");

internal static class WorkerArtifactOutputLimit
{
    internal const string EnvironmentVariable = "JALIUM_WORKS_WORKER_OUTPUT_BYTES";
    internal const string ErrorCode = "WORKER_OUTPUT_LIMIT";
    internal const int ExitCode = 8;
    private static long _maximumBytes;

    internal static long MaximumBytes => Volatile.Read(ref _maximumBytes);

    internal static void ConfigureFromEnvironment()
    {
        string? value = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (value is null) return;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) || bytes <= 0)
            throw new ArgumentException("工作进程的输出大小上限必须为正整数。");
        Volatile.Write(ref _maximumBytes, bytes);
    }

    internal static void CheckLength(long bytes)
    {
        long maximum = MaximumBytes;
        if (maximum > 0 && bytes > maximum)
            throw new WorkerOutputLimitException();
    }
}

/// <summary>Serializes staging writes so their positions and lengths stay within a worker's reserved space.</summary>
internal sealed class BoundedWorkerArtifactStream(FileStream stream, long maximumBytes) : Stream
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _exceeded;

    public override bool CanRead => false;
    public override bool CanSeek => stream.CanSeek;
    public override bool CanWrite => stream.CanWrite;
    public override long Length => stream.Length;

    public override long Position
    {
        get => stream.Position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _gate.Wait();
            try
            {
                CheckSpace(value);
                stream.Position = value;
            }
            finally { _gate.Release(); }
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _gate.Wait();
        try
        {
            long basis = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => stream.Position,
                SeekOrigin.End => stream.Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (offset < -basis) throw new IOException("无法定位到输出文件的起始位置之前。");
            CheckSpace(basis, offset);
            return stream.Seek(offset, origin);
        }
        finally { _gate.Release(); }
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        _gate.Wait();
        try
        {
            CheckSpace(value);
            stream.SetLength(value);
        }
        finally { _gate.Release(); }
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _gate.Wait();
        try
        {
            CheckSpace(stream.Position, buffer.Length);
            stream.Write(buffer);
        }
        finally { _gate.Release(); }
    }

    public override void WriteByte(byte value)
    {
        Span<byte> buffer = [value];
        Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckSpace(stream.Position, buffer.Length);
            await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public override void Flush()
    {
        _gate.Wait();
        try { stream.Flush(); }
        finally { _gate.Release(); }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await stream.FlushAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal void EnsureComplete()
    {
        if (_exceeded)
            throw new WorkerOutputLimitException();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gate.Dispose();
        base.Dispose(disposing);
    }

    private void CheckSpace(long position, long count = 0)
    {
        if (count <= maximumBytes - position) return;
        _exceeded = true;
        throw new WorkerOutputLimitException();
    }
}
