namespace PcSwitch.Core.Engine;

/// <summary>
/// Deux flux reliés en mémoire : ce qui est écrit d'un côté se lit de l'autre. Permet au moteur de copier
/// d'un dossier à l'autre du même PC avec exactement le même code qu'entre deux PC.
/// </summary>
public static class MemoryDuplex
{
    public static (Stream A, Stream B) Create(int capacity = 1024 * 1024)
    {
        var toB = new Ring(capacity);
        var toA = new Ring(capacity);
        return (new End(toA, toB), new End(toB, toA));
    }

    private sealed class Ring(int capacity)
    {
        private readonly byte[] _data = new byte[capacity];
        private readonly object _gate = new();
        private int _head, _count;
        private bool _writerClosed, _readerClosed;

        public int Read(Span<byte> target)
        {
            if (target.IsEmpty) return 0;
            lock (_gate)
            {
                while (_count == 0)
                {
                    if (_readerClosed) throw new IOException("Flux fermé.");
                    if (_writerClosed) return 0;
                    Monitor.Wait(_gate);
                }
                int n = Math.Min(Math.Min(target.Length, _count), _data.Length - _head);
                _data.AsSpan(_head, n).CopyTo(target);
                _head = (_head + n) % _data.Length;
                _count -= n;
                Monitor.PulseAll(_gate);
                return n;
            }
        }

        public void Write(ReadOnlySpan<byte> source)
        {
            lock (_gate)
            {
                while (!source.IsEmpty)
                {
                    while (_count == _data.Length && !_readerClosed && !_writerClosed) Monitor.Wait(_gate);
                    if (_readerClosed || _writerClosed) throw new IOException("Flux fermé.");
                    int tail = (_head + _count) % _data.Length;
                    int room = Math.Min(_data.Length - _count, _data.Length - tail);
                    int n = Math.Min(room, source.Length);
                    source[..n].CopyTo(_data.AsSpan(tail));
                    _count += n;
                    source = source[n..];
                    Monitor.PulseAll(_gate);
                }
            }
        }

        public void CloseWriter()
        {
            lock (_gate)
            {
                _writerClosed = true;
                Monitor.PulseAll(_gate);
            }
        }

        public void CloseReader()
        {
            lock (_gate)
            {
                _readerClosed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private sealed class End(Ring input, Ring output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(Span<byte> buffer) => input.Read(buffer);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => output.Write(buffer);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                output.CloseWriter();
                input.CloseReader();
            }
            base.Dispose(disposing);
        }
    }
}
