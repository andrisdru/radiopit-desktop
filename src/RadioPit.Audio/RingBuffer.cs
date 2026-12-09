namespace RadioPit.Audio;

/// <summary>Byte ring buffer: blocking writer (backpressure for the decoder), non-blocking reader.</summary>
public sealed class RingBuffer(int capacity)
{
    readonly byte[] _buf = new byte[capacity];
    readonly object _gate = new();
    int _read, _count;
    bool _closed;

    public int Capacity => _buf.Length;
    public int Count { get { lock (_gate) return _count; } }

    /// <summary>Blocks while full (up to timeout). Returns false if closed.</summary>
    public bool Write(ReadOnlySpan<byte> data, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (data.Length > 0)
        {
            lock (_gate)
            {
                while (_count == _buf.Length && !_closed)
                {
                    var left = deadline - Environment.TickCount64;
                    if (left <= 0) return false;
                    Monitor.Wait(_gate, (int)Math.Min(left, 100));
                }
                if (_closed) return false;
                var n = Math.Min(data.Length, _buf.Length - _count);
                var w = (_read + _count) % _buf.Length;
                var first = Math.Min(n, _buf.Length - w);
                data[..first].CopyTo(_buf.AsSpan(w));
                data[first..n].CopyTo(_buf);
                _count += n;
                data = data[n..];
            }
        }
        return true;
    }

    public int Read(Span<byte> dest)
    {
        lock (_gate)
        {
            var n = Math.Min(dest.Length, _count);
            var first = Math.Min(n, _buf.Length - _read);
            _buf.AsSpan(_read, first).CopyTo(dest);
            _buf.AsSpan(0, n - first).CopyTo(dest[first..]);
            _read = (_read + n) % _buf.Length;
            _count -= n;
            if (n > 0) Monitor.PulseAll(_gate);
            return n;
        }
    }

    public void Clear() { lock (_gate) { _read = 0; _count = 0; Monitor.PulseAll(_gate); } }
    public void Close() { lock (_gate) { _closed = true; Monitor.PulseAll(_gate); } }
    public void Reopen() { lock (_gate) { _closed = false; _read = 0; _count = 0; } }

    public bool WaitEmpty(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        lock (_gate)
        {
            while (_count > 0 && !_closed)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Min(left, 50));
            }
        }
        return true;
    }
}
