using System;
using System.Buffers.Binary;
using System.Text;

namespace Pentarchy.Engine.Core.Primitives;

/// <summary>
/// Represents the quantitative atom of the engine. Packs a 24-character description 
/// and an 8-byte floating-point number into an exact, immutable 32-byte hardware footprint.
/// </summary>
/// <remarks>
/// DESIGN JUSTIFICATION:
/// Convert this to a 'readonly struct' to avoid managed heap allocations, pointer-chasing, 
/// and Garbage Collection pressure. This structure guarantees that numbers are kept adjacent to 
/// their keys in memory, maximizing CPU L1/L2 cache locality during intensive systems loops.
/// </remarks>
public readonly struct AttributeTuple : IEquatable<AttributeTuple>
{
    public const int SizeInBytes = 32;
    private const int MaxKeyBytes = 24;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string? _key;

    public string Key => _key ?? string.Empty;
    public double Value { get; }

    public AttributeTuple(string key, double value)
    {
        if (key == null)
        {
            throw new ArgumentNullException(nameof(key), "Attribute key cannot be null.");
        }

        if (key.Contains('\0'))
        {
            throw new ArgumentException("Attribute key cannot contain embedded null characters.", nameof(key));
        }

        // Validate raw byte length rather than character count to safely accommodate multi-byte UTF-8 symbols
        if (Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
        {
            throw new ArgumentException($"Key exceeds the strict structural {MaxKeyBytes}-byte storage ceiling.", nameof(key));
        }

        _key = key;
        Value = value;
    }

    /// <summary>
    /// Flattens the quantitative primitive directly into a pre-allocated 32-byte destination span window.
    /// </summary>
    public void Serialize(Span<byte> destination)
    {
        if (!TrySerialize(destination))
        {
            throw new ArgumentException($"Serialization destination requires at least {SizeInBytes} bytes.", nameof(destination));
        }
    }

    /// <summary>
    /// Attempts to flatten the quantitative primitive into a 32-byte destination span without throwing.
    /// </summary>
    public bool TrySerialize(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            return false;
        }

        // 1. Clear the 32-byte slot segment to prevent random bit-bleed anomalies
        destination.Slice(0, SizeInBytes).Clear();

        // 2. Bytes 0-23: Serialize the key text into the front of the window
        Encoding.UTF8.GetBytes(Key, destination.Slice(0, MaxKeyBytes));

        // 3. Bytes 24-31: Write the 8-byte float value at the back of the window using IEEE 754 bit-conversion
        long valueBits = BitConverter.DoubleToInt64Bits(Value);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(MaxKeyBytes, 8), valueBits);
        return true;
    }

    /// <summary>
    /// Rehydrates a fixed 32-byte memory window back into a valid logical AttributeTuple primitive.
    /// </summary>
    public static AttributeTuple Deserialize(ReadOnlySpan<byte> slotData)
    {
        if (slotData.Length != SizeInBytes)
        {
            throw new ArgumentException($"Deserialization requires an exact {SizeInBytes}-byte window slot.", nameof(slotData));
        }

        ReadOnlySpan<byte> keyWindow = slotData.Slice(0, MaxKeyBytes);
        int nullIndex = keyWindow.IndexOf((byte)0x00);
        int keyByteLength = nullIndex >= 0 ? nullIndex : MaxKeyBytes;

        string key = StrictUtf8.GetString(keyWindow.Slice(0, keyByteLength));

        // Read the binary bits directly from the trailing 8-byte track
        long valueBits = BinaryPrimitives.ReadInt64LittleEndian(slotData.Slice(MaxKeyBytes, 8));
        double value = BitConverter.Int64BitsToDouble(valueBits);

        return new AttributeTuple(key, value);
    }

    /// <summary>
    /// Attempts to rehydrate a fixed 32-byte memory window without throwing on invalid length or UTF-8 corruption.
    /// </summary>
    public static bool TryDeserialize(ReadOnlySpan<byte> slotData, out AttributeTuple result)
    {
        result = default;
        if (slotData.Length != SizeInBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> keyWindow = slotData.Slice(0, MaxKeyBytes);
        int nullIndex = keyWindow.IndexOf((byte)0x00);
        int keyByteLength = nullIndex >= 0 ? nullIndex : MaxKeyBytes;
        ReadOnlySpan<byte> keyBytes = keyWindow.Slice(0, keyByteLength);

        if (!System.Text.Unicode.Utf8.IsValid(keyBytes))
        {
            return false;
        }

        string key = Encoding.UTF8.GetString(keyBytes);
        long valueBits = BinaryPrimitives.ReadInt64LittleEndian(slotData.Slice(MaxKeyBytes, 8));
        double value = BitConverter.Int64BitsToDouble(valueBits);

        result = new AttributeTuple(key, value);
        return true;
    }

    // High-performance value equality overrides to eliminate object boxing overhead
    public bool Equals(AttributeTuple other) => string.Equals(Key, other.Key, StringComparison.Ordinal) && Value.Equals(other.Value);
    public override bool Equals(object? obj) => obj is AttributeTuple other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Key, Value);
    public static bool operator ==(AttributeTuple left, AttributeTuple right) => left.Equals(right);
    public static bool operator !=(AttributeTuple left, AttributeTuple right) => !left.Equals(right);
}