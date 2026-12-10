using System.Buffers;

namespace SmartFileLauncher.Core.Index;

internal sealed class BitsetScratch : IDisposable
{
    private readonly List<ulong[]> _rented = [];

    internal int Count => _rented.Count;

    internal ulong[] Rent(int words)
    {
        var bits = ArrayPool<ulong>.Shared.Rent(Math.Max(1, words));
        bits.AsSpan().Clear();
        _rented.Add(bits);
        return bits;
    }

    internal ulong[] Copy(ulong[] source, int words)
    {
        var bits = Rent(words);
        source.AsSpan(0, Math.Min(source.Length, bits.Length)).CopyTo(bits);
        return bits;
    }

    internal void Release(ulong[] bits)
    {
        for (var i = _rented.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_rented[i], bits)) continue;
            _rented.RemoveAt(i);
            ArrayPool<ulong>.Shared.Return(bits);
            return;
        }
    }

    public void Dispose()
    {
        foreach (var bits in _rented) ArrayPool<ulong>.Shared.Return(bits);
        _rented.Clear();
    }
}
