using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class MemoryTelemetryVisualizer
{
    public static string RenderRegistryTelemetry(RegistryTelemetry telemetry)
    {
        StringBuilder sb = new();
        sb.AppendLine("  [REGISTRY TELEMETRY]");
        sb.AppendLine($"    ├─ Alignment   : {(telemetry.IsCacheLineAligned ? "ALIGNED 64B" : "UNALIGNED")}");
        sb.AppendLine($"    ├─ Pages       : {telemetry.AllocatedPages}/{telemetry.Capacity} allocated ({telemetry.AvailablePages} free)");
        sb.AppendLine($"    ├─ Active Slots: {telemetry.ActiveSlots} / {telemetry.Capacity * MemoryPage.MaxSlots}");
        sb.AppendLine($"    └─ Dirty Pages : {telemetry.DirtyPages}");
        return sb.ToString();
    }

    public static string RenderBlobArenaTelemetry(BlobArenaTelemetry telemetry, ReadOnlySpan<SlabTierTelemetry> tiers)
    {
        StringBuilder sb = new();
        sb.AppendLine("  [BLOB ARENA TELEMETRY]");
        sb.AppendLine($"    ├─ Alignment   : {(telemetry.IsCacheLineAligned ? "ALIGNED 64B" : "UNALIGNED")}");
        sb.AppendLine($"    ├─ Blocks      : {telemetry.UsedBlocks}/{telemetry.TotalBlocks} used ({telemetry.AvailableBlocks} free, MaxPayload={telemetry.MaxPayloadSize}B)");
        sb.AppendLine($"    └─ Retirements : {telemetry.PendingRetirements} pending epoch-deferred frees");

        for (int i = 0; i < tiers.Length; i++)
        {
            SlabTierTelemetry t = tiers[i];
            string prefix = i == tiers.Length - 1 ? "└─" : "├─";
            string bar = DrawBar(t.UsedBlocks, t.BlockCount, width: 12);
            sb.AppendLine($"      {prefix} Tier[{t.BlockSize,4}B] {bar} {t.UsedBlocks}/{t.BlockCount} used (Aligned64={t.IsCacheLineAligned})");
        }

        return sb.ToString();
    }

    private static string DrawBar(int used, int total, int width)
    {
        if (total <= 0)
        {
            return $"[{new string('░', width)}]";
        }

        int filled = (int)Math.Round(((double)used / total) * width);
        filled = Math.Clamp(filled, 0, width);
        return $"[{new string('█', filled)}{new string('░', width - filled)}]";
    }
}
