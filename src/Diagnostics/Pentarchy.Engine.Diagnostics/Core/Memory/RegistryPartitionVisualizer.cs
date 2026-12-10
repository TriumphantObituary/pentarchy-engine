using System;
using System.Numerics;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class RegistryPartitionVisualizer
{
    public static string RenderPartitionMap(ReadOnlySpan<RegistryPartitionView> partitions)
    {
        StringBuilder sb = new();
        sb.AppendLine($"  [FAST BUS DISJOINT PARTITIONS ({partitions.Length} workers)]");

        for (int i = 0; i < partitions.Length; i++)
        {
            RegistryPartitionView part = partitions[i];
            int activeSlots = 0;
            for (uint p = part.StartPageId; p < part.EndPageIdExclusive; p++)
            {
                activeSlots += BitOperations.PopCount(part.GetPage(p).AllocationMask & MemoryPage.ValidSlotMask);
            }

            string prefix = i == partitions.Length - 1 ? "└─" : "├─";
            sb.AppendLine($"    {prefix} Worker[{i}] Pages [{part.StartPageId}..{part.EndPageIdExclusive}) ({part.PageCount} pages, {activeSlots} active slots)");
        }

        return sb.ToString();
    }
}
