using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Kernel.Routing;

/// <summary>
/// Compact 64-bit (8-byte) hardware-aligned routing register addressing a specific slot
/// inside a WorldStateRegistry page along with its expected PageGeneration epoch.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = SizeInBytes)]
public readonly struct RoutingRegister : IEquatable<RoutingRegister>
{
    public const int SizeInBytes = 8;

    [FieldOffset(0)]
    private readonly ulong _packed;

    [FieldOffset(0)]
    public readonly uint PageId;

    [FieldOffset(4)]
    public readonly byte SlotIndex;

    [FieldOffset(5)]
    public readonly byte PageTypeMode;

    [FieldOffset(6)]
    public readonly ushort PageGeneration;

    public bool IsValid => PageGeneration != 0 && SlotIndex < MemoryPage.MaxSlots && PageTypeMode <= 2;

    public RoutingRegister(uint pageId, byte slotIndex, byte pageTypeMode, ushort pageGeneration)
    {
        if (slotIndex >= MemoryPage.MaxSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot index must be in [0..{MemoryPage.MaxSlots - 1}].");
        }

        if (pageTypeMode > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(pageTypeMode), "PageTypeMode must be 0 (Attribute), 1 (Metadata), or 2 (Graph).");
        }

        if (pageGeneration == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageGeneration), "PageGeneration 0 is reserved for unallocated/invalid registers.");
        }

        _packed = 0;
        PageId = pageId;
        SlotIndex = slotIndex;
        PageTypeMode = pageTypeMode;
        PageGeneration = pageGeneration;
    }

    public ulong ToUInt64() => _packed;

    public static RoutingRegister FromUInt64(ulong raw)
    {
        uint pageId = (uint)(raw & 0xFFFFFFFFUL);
        byte slotIndex = (byte)((raw >> 32) & 0xFFUL);
        byte pageTypeMode = (byte)((raw >> 40) & 0xFFUL);
        ushort pageGeneration = (ushort)((raw >> 48) & 0xFFFFUL);

        return pageGeneration == 0
            ? default
            : new RoutingRegister(pageId, slotIndex, pageTypeMode, pageGeneration);
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination span must be at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination, _packed);
    }

    public static RoutingRegister ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < SizeInBytes)
        {
            throw new ArgumentException($"Source span must be at least {SizeInBytes} bytes.", nameof(source));
        }

        ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(source);
        return FromUInt64(raw);
    }

    public bool Equals(RoutingRegister other) => _packed == other._packed;
    public override bool Equals(object? obj) => obj is RoutingRegister other && Equals(other);
    public override int GetHashCode() => _packed.GetHashCode();
    public static bool operator ==(RoutingRegister left, RoutingRegister right) => left.Equals(right);
    public static bool operator !=(RoutingRegister left, RoutingRegister right) => !left.Equals(right);

    public override string ToString() =>
        IsValid
            ? $"Reg[Page:{PageId}, Slot:{SlotIndex}, Mode:{PageTypeMode}, PGen:{PageGeneration}]"
            : "Reg[INVALID]";
}