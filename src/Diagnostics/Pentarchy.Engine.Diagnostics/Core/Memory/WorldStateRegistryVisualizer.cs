using System;
using System.Numerics;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class WorldStateRegistryVisualizer
{
    public static string RenderRegistryDashboard(WorldStateRegistry registry, int totalPages)
    {
        ArgumentNullException.ThrowIfNull(registry);

        int safeTotalPages = Math.Clamp(totalPages, 0, registry.Capacity);
        long totalBytes = (long)safeTotalPages * MemoryPage.PageSize;

        StringBuilder sb = new();
        sb.AppendLine("=============================================================================");
        sb.AppendLine("   PENTARCHY RUNTIME CORE REGISTRY SCHEMATIC MAP");
        sb.AppendLine("=============================================================================");
        sb.AppendLine($"  TOTAL MANAGED SPACE : {totalBytes} Bytes ({safeTotalPages}/{registry.Capacity} Pages × 1024B | Free: {registry.AvailablePages})");
        sb.AppendLine("  PAGE DISTRIBUTION TOPOLOGY:");
        sb.AppendLine("  ───────────────────────────────────────────────────────────────────────────");

        for (uint i = 0; i < (uint)safeTotalPages; i++)
        {
            MemoryPage page = registry.GetPage(i);
            ulong ownerId = page.EntityId;
            ushort pageGen = page.PageGeneration;
            int activeSlots = BitOperations.PopCount(page.AllocationMask);
            string modeLabel = ResolveModeLabel(page.PageTypeMode, activeSlots, ownerId);

            double activePercentage = ((double)activeSlots / MemoryPage.MaxSlots) * 100.0;
            string barGraph = DrawMicroStatusBar(activeSlots, MemoryPage.MaxSlots);

            sb.AppendLine($"  [PAGE {i:D2}] ── [{modeLabel,-10}] ── PGEN: {pageGen,-5} ── OWNER: {ownerId,-10}");
            sb.AppendLine($"          Allocation Density: {barGraph} {activeSlots:D2}/{MemoryPage.MaxSlots} slots ({activePercentage:F1}%)");
            sb.AppendLine("  ───────────────────────────────────────────────────────────────────────────");
        }

        return sb.ToString();
    }

    private static string ResolveModeLabel(byte pageTypeMode, int activeSlots, ulong ownerId)
    {
        if (activeSlots == 0 && ownerId == 0UL)
        {
            return "UNASSIGNED";
        }

        return pageTypeMode switch
        {
            0 => "ATTRIBUTES",
            1 => "TAGS",
            2 => "GRAPH EDGES",
            _ => $"MODE_{pageTypeMode}"
        };
    }

    private static string DrawMicroStatusBar(int active, int max)
    {
        int totalBlocks = 15;
        int filledBlocks = Math.Clamp((int)Math.Round((double)active / max * totalBlocks), 0, totalBlocks);
        return "[" + new string('■', filledBlocks) + new string('·', totalBlocks - filledBlocks) + "]";
    }
}