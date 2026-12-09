using System;
using System.Text;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Diagnostics.Primitives;

/// <summary>
/// Provides debugging diagnostics for parsing textual MetadataTags and scanning padding profiles.
/// </summary>
public static class MetadataTagVisualizer
{
    public static string Render(MetadataTag tag)
    {
        string value = tag.Value ?? string.Empty;
        int utf8Bytes = Encoding.UTF8.GetByteCount(value);

        Span<byte> scratch = stackalloc byte[MetadataTag.MaxTagSize];
        tag.Serialize(scratch);

        StringBuilder sb = new();
        sb.AppendLine($"[MetadataTag] \"{value}\" ({utf8Bytes}/{MetadataTag.MaxTagSize} bytes)");

        sb.Append("  Slot Bytes (00..31): [");
        for (int i = 0; i < scratch.Length; i++)
        {
            byte b = scratch[i];
            if (b == 0x00)
            {
                sb.Append('·');
            }
            else if (b is >= 32 and <= 126)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('¤');
            }
        }
        sb.AppendLine("]");

        sb.Append("  Hex Window         : ");
        for (int i = 0; i < scratch.Length; i++)
        {
            if (i > 0 && i % 8 == 0)
            {
                sb.Append(" ");
            }
            sb.Append($"{scratch[i]:X2} ");
        }
        sb.AppendLine();

        return sb.ToString();
    }
}