using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class SdkInputBudgetTests
{
    [Fact]
    public Task NativeSampleUsesPublicSdkBudgetsAndRevocation() => ResourceLimitsExample.RunAsync(default);

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(31, 7, false)]
    [InlineData(79, 65536, true)]
    [InlineData(65535, 65536, false)]
    [InlineData(65536, 65536, true)]
    [InlineData(65537, 1701, false)]
    public async Task OverflowConsumesOnlyOneLookaheadByte(int limit, int chunk, bool withPassword)
    {
        using var input = new SequentialText(limit + 16384, chunk);
        var options = new WorksOpenOptions("input.txt", MaximumBytes: limit);
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => withPassword
            ? WorksSdk.OpenProtectedAsync(input, options, "fixture")
            : WorksSdk.OpenAsync(input, options));
        Assert.Equal("RESOURCE_LIMIT", error.Diagnostic.Code);
        Assert.Equal(limit + 1, input.Consumed);
        Assert.Equal(limit + 1, input.FurthestRequested);
        Assert.True(input.CanRead);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(11, 2)]
    [InlineData(65536, 65536)]
    [InlineData(65537, 4096)]
    public async Task AnExactFitStillParsesAndTheCallerOwnsTheStream(int length, int chunk)
    {
        using var input = new SequentialText(length, chunk);
        await using var session = await WorksSdk.OpenAsync(input, new WorksOpenOptions("exact.txt", MaximumBytes: length));
        Assert.Equal(length, Assert.Single(Assert.IsType<TextDocument>(session.GetSnapshot().Document).Paragraphs).Text.Length);
        Assert.Equal(length, input.Consumed);
        Assert.Equal(length + 1, input.FurthestRequested);
        Assert.True(input.CanRead);
    }

    [Fact]
    public async Task CancellationDuringAShortReadStopsBeforeTheNextRequest()
    {
        using var source = new CancellationTokenSource();
        using var input = new SequentialText(1024, 7, source.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WorksSdk.OpenAsync(input, new WorksOpenOptions("draft.txt", MaximumBytes: 32), source.Token));
        Assert.Equal(7, input.Consumed);
        Assert.True(input.CanRead);
    }

    [Fact]
    public async Task LimitIsRelativeToTheCurrentPositionAndLeavesTheRestUntouched()
    {
        using var input = new MemoryStream("skipABCDefgh"u8.ToArray()) { Position = 4 };
        var error = await Assert.ThrowsAsync<WorksSdkException>(() =>
            WorksSdk.OpenAsync(input, new WorksOpenOptions("offset.txt", MaximumBytes: 3)));
        Assert.Equal("RESOURCE_LIMIT", error.Diagnostic.Code);
        Assert.Equal(8, input.Position);
        Assert.Equal((int)'e', input.ReadByte());
    }

    private sealed class SequentialText(int length, int chunk, Action? afterRead = null) : Stream
    {
        internal int Consumed { get; private set; }
        internal int FurthestRequested { get; private set; }
        private bool _closed;
        public override bool CanRead => !_closed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FurthestRequested = Math.Max(FurthestRequested, Consumed + buffer.Length);
            int count = Math.Min(length - Consumed, Math.Min(chunk, buffer.Length));
            buffer.Span[..count].Fill((byte)'x');
            Consumed += count;
            afterRead?.Invoke();
            return ValueTask.FromResult(count);
        }

        protected override void Dispose(bool disposing) { _closed = true; base.Dispose(disposing); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
