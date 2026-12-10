using System;
using System.Runtime.InteropServices;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Deterministic RAII wrapper over cache-line-aligned unmanaged memory.
/// Guarantees 64-byte alignment, zero-initialization on allocation, and
/// explicit zero-clearing prior to release on disposal.
/// </summary>
internal sealed unsafe class AlignedNativeSlab : IDisposable
{
    public const nuint CacheLineSize = 64;

    private byte* _ptr;
    private readonly nuint _byteLength;
    private bool _disposed;

    public byte* Pointer
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _ptr;
        }
    }

    public nuint ByteLength => _byteLength;

    public bool IsAligned64 => !_disposed && _ptr != null && ((nuint)_ptr & (CacheLineSize - 1)) == 0;

    public AlignedNativeSlab(nuint byteLength, nuint alignment = CacheLineSize)
    {
        if (byteLength == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Slab byte length must be greater than zero.");
        }

        _byteLength = byteLength;
        _ptr = (byte*)NativeMemory.AlignedAlloc(byteLength, alignment);
        NativeMemory.Clear(_ptr, byteLength);
    }

    public Span<byte> AsSpan(int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new Span<byte>(_ptr, length);
    }

    public ReadOnlySpan<byte> AsReadOnlySpan(int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new ReadOnlySpan<byte>(_ptr, length);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ptr != null)
        {
            NativeMemory.Clear(_ptr, _byteLength);
            NativeMemory.AlignedFree(_ptr);
            _ptr = null;
        }
    }
}
