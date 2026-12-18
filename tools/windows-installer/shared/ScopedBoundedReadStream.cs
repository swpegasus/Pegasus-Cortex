using System.Runtime.ExceptionServices;

#if PEGASUS_ISOLATED_HASH_READER
namespace Pegasus.InstallerBuild.IsolatedHashReader;
#else
namespace Pegasus.InstallerBuild.Shared;
#endif

// Mechanical synchronous stream lifetime and read limits only. It does not
// decide which files are package content or establish any input authority.
internal sealed class ScopedBoundedReadStream : Stream
{
    internal sealed class Budget(long maximum)
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        internal long Maximum { get; } = maximum > 0 ? maximum : throw new ArgumentOutOfRangeException(nameof(maximum));
        internal long Consumed { get; private set; }
        internal void Add(int count) { RequireOwner(); Consumed = checked(Consumed + count); }
        internal void RequireOwner()
        {
            if (Environment.CurrentManagedThreadId != thread)
                throw new InvalidOperationException("The shared read budget is confined to its synchronous owner thread.");
        }
    }

    private readonly Stream inner;
    private readonly Budget total;
    private readonly long maximum;
    private readonly int thread = Environment.CurrentManagedThreadId;
    private long consumed;
    private bool closed;

    private ScopedBoundedReadStream(Stream inner, long maximum, Budget total)
    {
        this.inner = inner;
        this.maximum = maximum > 0 ? maximum : throw new ArgumentOutOfRangeException(nameof(maximum));
        this.total = total;
        total.RequireOwner();
    }

    internal static void Visit(Stream inner, long perEntryMaximum, Budget total, Action<Stream> visit)
    {
        ArgumentNullException.ThrowIfNull(inner); ArgumentNullException.ThrowIfNull(total); ArgumentNullException.ThrowIfNull(visit);
        var stream = new ScopedBoundedReadStream(inner, perEntryMaximum, total);
        Exception? primary = null;
        try { visit(stream); } catch (Exception error) { primary = error; }
        Exception? close = null;
        try { stream.Dispose(); } catch (Exception error) { close = error; }
        if (primary is not null && close is not null) throw new AggregateException("Stream inspection and close failed.", primary, close);
        if (primary is not null) ExceptionDispatchInfo.Capture(primary).Throw();
        if (close is not null) ExceptionDispatchInfo.Capture(close).Throw();
    }

    public override bool CanRead => !closed && inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        RequireOwner();
        ObjectDisposedException.ThrowIf(closed, this);
        if (buffer.Length == 0) return 0;
        long remaining = Math.Min(maximum - consumed, total.Maximum - total.Consumed);
        // Refuse the exact-limit case instead of probing past the byte budget.
        if (remaining <= 0) throw new InvalidDataException("Stream bytes reached their bound before EOF.");
        int count = inner.Read(buffer[..checked((int)Math.Min(buffer.Length, remaining))]);
        consumed = checked(consumed + count); total.Add(count);
        return count;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    private void RequireOwner()
    {
        if (Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("The scoped stream is confined to its synchronous callback thread.");
        total.RequireOwner();
    }
    protected override void Dispose(bool disposing)
    {
        RequireOwner();
        if (closed) return;
        closed = true;
        try { if (disposing) inner.Dispose(); }
        finally { base.Dispose(disposing); }
    }
}
