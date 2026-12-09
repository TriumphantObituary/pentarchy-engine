using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class UnmanagedBlobArenaVisualizer
{
    public static string RenderArenaSummary(UnmanagedBlobArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);

        int totalBlocks = arena.BlockCount;
        int availableBlocks = arena.AvailableBlocks;
        int allocatedBlocks = Math.Max(0, totalBlocks - availableBlocks);
        double utilization = totalBlocks > 0 ? ((double)allocatedBlocks / totalBlocks) * 100.0 : 0.0;
        string bar = DrawMicroStatusBar(allocatedBlocks, totalBlocks);

        StringBuilder sb = new();
        sb.AppendLine("=============================================================================");
        sb.AppendLine("   PENTARCHY UNMANAGED BLOB ARENA TELEMETRY");
        sb.AppendLine("=============================================================================");
        sb.AppendLine($"  BASE TIER BLOCK SIZE : {arena.BlockSize} Bytes │ MAX PAYLOAD : {arena.MaxPayloadSize} Bytes");
        sb.AppendLine($"  TOTAL SLAB BLOCKS    : {totalBlocks} │ FREE : {availableBlocks} │ ALLOCATED : {allocatedBlocks}");
        sb.AppendLine($"  SLAB UTILIZATION     : {bar} {allocatedBlocks}/{totalBlocks} ({utilization:F1}%)");
        sb.AppendLine("=============================================================================");
        return sb.ToString();
    }

    public static string RenderHandleInspection(UnmanagedBlobArena arena, BlobHandle handle, int previewBytes = 32)
    {
        ArgumentNullException.ThrowIfNull(arena);

        if (previewBytes < 0)
        {
            previewBytes = 0;
        }

        StringBuilder sb = new();
        sb.AppendLine("  ┌─── BLOB HANDLE INSPECTOR ─────────────────────────────────────────────────");
        sb.AppendLine($"  │ Offset: 0x{handle.Offset:X8} ({handle.Offset}) │ Length: {handle.Length}B │ Gen: {handle.Generation} │ IsNull: {handle.IsNull}");

        if (handle.IsNull)
        {
            sb.AppendLine("  └── Status: [NULL / EMPTY HANDLE]");
            return sb.ToString();
        }

        try
        {
            ReadOnlySpan<byte> payload = arena.Read(handle);
            int shown = Math.Min(payload.Length, previewBytes);

            sb.AppendLine($"  ├── Status: [VALID / ACTIVE] ({payload.Length} bytes readable)");
            sb.Append("  ├── Hex Preview: ");
            for (int i = 0; i < shown; i++)
            {
                sb.Append($"{payload[i]:X2} ");
            }
            if (payload.Length > shown)
            {
                sb.Append($"... (+{payload.Length - shown}B)");
            }
            sb.AppendLine();

            sb.Append("  └── ASCII Preview: ");
            for (int i = 0; i < shown; i++)
            {
                byte b = payload[i];
                sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
            }
            if (payload.Length > shown)
            {
                sb.Append("...");
            }
            sb.AppendLine();
        }
        catch (ObjectDisposedException)
        {
            sb.AppendLine("  └── Status: [ARENA DISPOSED]");
        }
        catch (InvalidOperationException ex)
        {
            sb.AppendLine($"  └── Status: [INVALID / STALE HANDLE] ({ex.Message})");
        }

        return sb.ToString();
    }

    private static string DrawMicroStatusBar(int active, int max)
    {
        const int totalBlocks = 15;
        if (max <= 0)
        {
            return "[" + new string('·', totalBlocks) + "]";
        }

        int filledBlocks = Math.Clamp((int)Math.Round((double)active / max * totalBlocks), 0, totalBlocks);
        return "[" + new string('■', filledBlocks) + new string('·', totalBlocks - filledBlocks) + "]";
    }
}