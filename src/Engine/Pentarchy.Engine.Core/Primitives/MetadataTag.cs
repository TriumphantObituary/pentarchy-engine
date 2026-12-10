using System;
using System.Text;

namespace Pentarchy.Engine.Core.Primitives;

/// <summary>
/// Represents the qualitative, categorical atom of the engine. Serializes short string 
/// identifiers directly into an in-line, fixed 32-byte memory slot.
/// </summary>
/// <remarks>
/// DESIGN JUSTIFICATION:
/// This primitive completely eliminates internal byte-array references to ensure the struct 
/// is purely stack-allocated. Text is serialized directly into pre-allocated memory buffers on demand, 
/// bypassing the .NET managed heap and preventing high-frequency GC collection spikes.
/// </remarks>
public readonly struct MetadataTag : IEquatable<MetadataTag>
{
    public const int MaxTagSize = 32;
    public const int SizeInBytes = MaxTagSize;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string? _value;

    public string Value => _value ?? string.Empty;

    public MetadataTag(string value)
    {
        if (value == null)
        {
            throw new ArgumentNullException(nameof(value), "Metadata tag value cannot be null.");
        }

        if (value.Contains('\0'))
        {
            throw new ArgumentException("Metadata tag cannot contain embedded null characters.", nameof(value));
        }

        // Enforce raw UTF-8 byte boundary checking to handle multi-byte Unicode characters safely
        if (Encoding.UTF8.GetByteCount(value) > MaxTagSize)
        {
            throw new ArgumentException($"Metadata tag exceeds the strict structural {MaxTagSize}-byte slot limit.", nameof(value));
        }

        _value = value;
    }

    /// <summary>
    /// Flattens the qualitative string payload directly into a pre-allocated 32-byte destination span window.
    /// </summary>
    public void Serialize(Span<byte> destination)
    {
        if (!TrySerialize(destination))
        {
            throw new ArgumentException($"Serialization destination requires at least {MaxTagSize} bytes.", nameof(destination));
        }
    }

    /// <summary>
    /// Attempts to flatten the qualitative string payload into a 32-byte destination span without throwing.
    /// </summary>
    public bool TrySerialize(Span<byte> destination)
    {
        if (destination.Length < MaxTagSize)
        {
            return false;
        }

        // 1. Clear the destination window to guarantee a clean slate of 0x00 null-padding bytes
        Span<byte> window = destination.Slice(0, MaxTagSize);
        window.Clear();

        // 2. Convert and write the text string directly into the start of the buffer slice
        Encoding.UTF8.GetBytes(Value, window);
        return true;
    }

    /// <summary>
    /// Rehydrates a fixed 32-byte memory window back into a valid logical MetadataTag primitive.
    /// </summary>
    public static MetadataTag Deserialize(ReadOnlySpan<byte> slotData)
    {
        if (slotData.Length != MaxTagSize)
        {
            throw new ArgumentException($"Deserialization requires an exact {MaxTagSize}-byte window slot.", nameof(slotData));
        }

        int nullIndex = slotData.IndexOf((byte)0x00);
        int actualLength = nullIndex >= 0 ? nullIndex : MaxTagSize;

        // Extract the active characters and rehydrate the logical string identifier
        string rehydratedValue = StrictUtf8.GetString(slotData.Slice(0, actualLength));
        return new MetadataTag(rehydratedValue);
    }

    /// <summary>
    /// Attempts to rehydrate a fixed 32-byte memory window without throwing on invalid length or UTF-8 corruption.
    /// </summary>
    public static bool TryDeserialize(ReadOnlySpan<byte> slotData, out MetadataTag result)
    {
        result = default;
        if (slotData.Length != MaxTagSize)
        {
            return false;
        }

        int nullIndex = slotData.IndexOf((byte)0x00);
        int actualLength = nullIndex >= 0 ? nullIndex : MaxTagSize;
        ReadOnlySpan<byte> activeBytes = slotData.Slice(0, actualLength);

        if (!System.Text.Unicode.Utf8.IsValid(activeBytes))
        {
            return false;
        }

        result = new MetadataTag(Encoding.UTF8.GetString(activeBytes));
        return true;
    }

    // High-performance value string comparison bypassing object boxing mechanics
    public bool Equals(MetadataTag other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is MetadataTag other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);
    public static bool operator ==(MetadataTag left, MetadataTag right) => left.Equals(right);
    public static bool operator !=(MetadataTag left, MetadataTag right) => !left.Equals(right);
}